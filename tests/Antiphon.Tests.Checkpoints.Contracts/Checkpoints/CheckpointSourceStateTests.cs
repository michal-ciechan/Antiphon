using System.Diagnostics;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Antiphon.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

[Category("Integration")]
[Category("C835")]
// Git lane (group-110 round 7): its children are git and sh on repositories it owns; no build, no tool process and no test host, so it runs beside the checkpoint-tool lane.
[ParallelLimiter<CheckpointGitSpawnLimit>]
// The source capture both modes take (operator, 2026-12-21): HEAD, the tracked status and the hidden index flags, read
// twice. Untracked and ignored files are never listed or read.
public sealed class CheckpointSourceStateTests
{
    [Test]
    public void git_fixture_cleanup_removes_read_only_contents()
    {
        var root = Path.Combine(Path.GetTempPath(), "c835-cleanup-" + Guid.NewGuid().ToString("N"));
        var nested = Directory.CreateDirectory(Path.Combine(root, "nested")).FullName;
        var file = Path.Combine(nested, "object");
        File.WriteAllText(file, "git object");
        File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.ReadOnly);
        File.SetAttributes(nested, File.GetAttributes(nested) | FileAttributes.ReadOnly);
        try
        {
            GitFixtureCleanup.Delete(root);
            Directory.Exists(root).ShouldBeFalse("read-only-git-objects-and-directory-removed");
        }
        finally { GitFixtureCleanup.Delete(root); }
    }

    [Test]
    public void untracked_non_utf8_name_is_never_read()
    {
        // Linux only: a file name byte that is not UTF-8 (NTFS names are UTF-16). Untracked files are never listed
        // (operator, 2026-12-21: tracked files only), so such a name cannot make the capture unknown.
        // APFS (macOS) also refuses a name that is not valid UTF-8 (EILSEQ), so no such file can exist there.
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
            Skip.Test("non-UTF-8 file names need a byte-named filesystem");
        var repo = new GitFixture();
        try { NonUtf8NameIsNotRead(repo); }
        finally
        {
            // .NET cannot name this file, so it cannot delete it: without this it kept its fixture and the run's
            // /tmp/aslot-* lease on disk for good.
            using (var remove = Process.Start(new ProcessStartInfo("/bin/sh", ["-c", "rm -f -- bad*name"]) { WorkingDirectory = repo.Root })!)
                remove.WaitForExit();
            repo.Dispose();
        }
        Directory.Exists(repo.Root).ShouldBeFalse("the fixture leaves nothing behind");
    }

    private static void NonUtf8NameIsNotRead(GitFixture repo)
    {
        var before = Directory.GetFiles(repo.Root).Length;
        var touch = new ProcessStartInfo("/bin/sh") { WorkingDirectory = repo.Root, UseShellExecute = false };
        foreach (var argument in new[] { "-c", "printf 'x' > \"$(printf 'bad\\377name')\"" })
            touch.ArgumentList.Add(argument);
        using (var made = Process.Start(touch)!) { made.WaitForExit(); made.ExitCode.ShouldBe(0); }
        Directory.GetFiles(repo.Root).Length.ShouldBe(before + 1, "the byte-named file exists");

        var observation = SourceSnapshot.CaptureHead(repo.Root);
        observation.CaptureStatus.ShouldBe("known", observation.ErrorCode);
        observation.DirtyFiles.ShouldBe(0);
    }

    [Test]
    public void clean_untracked_and_ignored_files_match_head()
    {
        using var repo = new GitFixture();
        var clean = SourceSnapshot.CaptureHead(repo.Root);
        clean.CaptureStatus.ShouldBe("known");
        clean.DirtyFiles.ShouldBe(0);
        clean.Commit.ShouldBe(repo.Git("rev-parse", "HEAD").Trim());
        // Independent framing vector for a clean tree: the label, the HEAD bytes and an empty tracked status.
        using (var framed = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            Frame(framed, "head"u8.ToArray());
            Frame(framed, Encoding.UTF8.GetBytes(clean.Commit!));
            Frame(framed, []);
            clean.Fingerprint.ShouldBe(Convert.ToHexStringLower(framed.GetHashAndReset()), "fixed-vector-parity");
        }

        // Untracked and ignored files are never listed or read.
        repo.Write("loose.txt", "loose\n");
        repo.Write("bin-c835/generated.txt", "ignored");
        repo.Write("obj/generated.txt", "ignored");
        repo.Write(".antiphon/generated.txt", "ignored");
        var withOutputs = SourceSnapshot.CaptureHead(repo.Root);
        withOutputs.DirtyFiles.ShouldBe(0, "untracked-and-ignored-are-not-dirty");
        withOutputs.Fingerprint.ShouldBe(clean.Fingerprint, "untracked-and-ignored-stability");

        repo.Write("bin-c835/tracked.txt", "changed");
        SourceSnapshot.CaptureHead(repo.Root).DirtyFiles.ShouldBe(1, "tracked-output-must-count");
    }

    [Test]
    public void index_and_worktree_edits_are_dirty()
    {
        using var repo = new GitFixture();
        var clean = SourceSnapshot.CaptureHead(repo.Root);
        repo.Write("seed.txt", "worktree edit");
        var unstaged = SourceSnapshot.CaptureHead(repo.Root);
        unstaged.DirtyFiles.ShouldBe(1, "unstaged");
        unstaged.Fingerprint.ShouldNotBe(clean.Fingerprint);

        repo.Git("add", "seed.txt");
        var staged = SourceSnapshot.CaptureHead(repo.Root);
        staged.DirtyFiles.ShouldBe(1, "staged");
        staged.Fingerprint.ShouldNotBe(unstaged.Fingerprint, "index-participates");
        repo.Write("seed.txt", "seed\n");
        var restoredWorktree = SourceSnapshot.CaptureHead(repo.Root);
        restoredWorktree.DirtyFiles.ShouldBe(1, "staged-with-worktree-restored");
        restoredWorktree.Fingerprint.ShouldNotBe(clean.Fingerprint);

        repo.Git("restore", "--staged", "--worktree", "seed.txt");
        File.Delete(Path.Combine(repo.Root, "seed.txt"));
        SourceSnapshot.CaptureHead(repo.Root).DirtyFiles!.Value.ShouldBeGreaterThan(0, "tracked-deletion");
        repo.Git("restore", "--worktree", "seed.txt");
        File.Move(Path.Combine(repo.Root, "seed.txt"), Path.Combine(repo.Root, "renamed.txt"));
        SourceSnapshot.CaptureHead(repo.Root).DirtyFiles!.Value.ShouldBeGreaterThan(0, "rename-is-a-tracked-deletion");
        File.Move(Path.Combine(repo.Root, "renamed.txt"), Path.Combine(repo.Root, "seed.txt"));
        File.WriteAllBytes(Path.Combine(repo.Root, "seed.txt"), [0, 255, 0, 1]);
        SourceSnapshot.CaptureHead(repo.Root).DirtyFiles.ShouldBe(1, "binary-worktree-change");
    }

    [Test]
    public void untracked_contents_and_paths_do_not_affect_identity()
    {
        using var repo = new GitFixture();
        var clean = SourceSnapshot.CaptureHead(repo.Root);
        const string unicode = "sp ace-\u00e9.txt";
        repo.Write(unicode, "one\r\ntwo\r\n");
        SourceSnapshot.CaptureHead(repo.Root).Fingerprint.ShouldBe(clean.Fingerprint, "untracked-file");
        repo.Write(unicode, "two\r\nthree\r\n");
        SourceSnapshot.CaptureHead(repo.Root).Fingerprint.ShouldBe(clean.Fingerprint, "untracked-content");
        File.Move(Path.Combine(repo.Root, unicode), Path.Combine(repo.Root, "other.txt"));
        var moved = SourceSnapshot.CaptureHead(repo.Root);
        moved.Fingerprint.ShouldBe(clean.Fingerprint, "untracked-path");
        moved.DirtyFiles.ShouldBe(0);
    }

    [Test]
    public void failed_or_unstable_capture_is_unknown()
    {
        var missing = SourceSnapshot.CaptureHead(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        missing.CaptureStatus.ShouldBe("unknown", "failed-git-is-unknown");
        missing.DirtyFiles.ShouldBeNull();

        using var repo = new GitFixture();
        var head = repo.Git("rev-parse", "HEAD").Trim();
        var unstable = SourceSnapshot.CaptureHead(repo.Root, new ScriptedHead(_ => (
            new HeadReading(repo.Root, head, null, 0, []),
            new HeadReading(repo.Root, head, null, 1, " M seed.txt\0"u8.ToArray()))));
        unstable.CaptureStatus.ShouldBe("unknown", "two-reading-race-is-unknown");
        unstable.ErrorCode.ShouldBe("capture_changed");
        unstable.DirtyFiles.ShouldBeNull();
        SourceSnapshot.CaptureHead(repo.Root, new ScriptedHead(_ => throw new IOException("injected")))
            .ErrorCode.ShouldBe("file_io", "injected-read-failure");
        SourceSnapshot.CaptureHead(repo.Root, new ScriptedHead(_ => throw new SourceReadException("libgit2_failed")))
            .ErrorCode.ShouldBe("libgit2_failed", "reader-refusal-is-unknown");

        // A version 4 index is not read in process: libgit2 declines and git reads it (same identity as v2).
        var asVersion2 = SourceSnapshot.CaptureHead(repo.Root);
        repo.Git("update-index", "--index-version", "4");
        var asVersion4 = SourceSnapshot.CaptureHead(repo.Root);
        asVersion4.CaptureStatus.ShouldBe("known", "index-version-4-through-git");
        asVersion4.Fingerprint.ShouldBe(asVersion2.Fingerprint, "index-version-does-not-change-identity");
        repo.Git("update-index", "--index-version", "2");

        var noHead = Path.Combine(Path.GetTempPath(), "c835-unborn-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(noHead);
        try
        {
            GitFixture.Run("git", noHead, "init", "-q");
            SourceSnapshot.CaptureHead(noHead).CaptureStatus.ShouldBe("unknown", "unborn-head");
        }
        finally { GitFixtureCleanup.Delete(noHead); }
    }

    private static void Frame(IncrementalHash hash, byte[] bytes)
    {
        Span<byte> length = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(length, bytes.Length);
        hash.AppendData(length);
        hash.AppendData(bytes);
    }

    // The two readings a capture compares, scripted; the other git questions are not asked by a capture.
    private sealed class ScriptedHead(Func<string, (HeadReading, HeadReading)> read) : ICheckpointGit
    {
        public (HeadReading First, HeadReading Second) ReadHeadTwice(string repository) => read(repository);
        public string DescribeHead(string worktree) => throw new NotSupportedException();
        public string DescribeBranch(string worktree) => throw new NotSupportedException();
        public string DiagnosticSnapshot(string worktree, bool trackedOnly) => throw new NotSupportedException();
        public byte[] ReadCommittedFile(string repository, string commit, string path) => throw new NotSupportedException();
    }

    [Test]
    public void tool_snapshot_is_known_from_a_nested_folder_and_a_linked_worktree()
    {
        using var repo = new GitFixture();
        var nested = Path.Combine(repo.Root, "nested folder");
        Directory.CreateDirectory(nested);
        string? previous = null;
        foreach (var kind in new[] { "clean", "tracked", "staged-new" })
        {
            if (kind == "tracked") repo.Write("seed.txt", "edited");
            if (kind == "staged-new")
            {
                repo.Write("new-\u00e9.txt", "bytes");
                repo.Git("add", "new-\u00e9.txt");
            }
            var tool = SourceSnapshot.CaptureHead(nested);
            tool.CaptureStatus.ShouldBe("known", kind);
            tool.Commit.ShouldBe(repo.Git("rev-parse", "HEAD").Trim(), kind);
            tool.DirtyFiles.ShouldBe(kind switch { "clean" => 0, "tracked" => 1, _ => 2 }, kind);
            tool.Fingerprint.ShouldNotBe(previous, kind + " changes the fingerprint");
            SourceSnapshot.CaptureHead(repo.Root).Fingerprint.ShouldBe(tool.Fingerprint, kind + ": a nested folder names its repository");
            previous = tool.Fingerprint;
        }

        repo.Git("restore", "--staged", "--worktree", "seed.txt");
        repo.Git("rm", "-q", "--cached", "new-\u00e9.txt");
        File.Delete(Path.Combine(repo.Root, "new-\u00e9.txt"));
        var linked = Path.Combine(Path.GetTempPath(), "c835-linked-" + Guid.NewGuid().ToString("N"));
        try
        {
            repo.Git("worktree", "add", "--detach", linked);
            File.Exists(Path.Combine(linked, ".git")).ShouldBeTrue("linked-worktree-git-file");
            var linkedNested = Path.Combine(linked, "nested folder");
            Directory.CreateDirectory(linkedNested);
            var tool = SourceSnapshot.CaptureHead(linkedNested);
            tool.CaptureStatus.ShouldBe("known");
            tool.Fingerprint.ShouldBe(SourceSnapshot.CaptureHead(repo.Root).Fingerprint, "linked-root-equality");
        }
        finally
        {
            repo.Git("worktree", "remove", "--force", linked);
        }
    }

    [Test]
    [Arguments("rm-cached")]
    [Arguments("directory-to-file")]
    [Arguments("intent-to-add")]
    [Arguments("index-version-4")]
    public void tool_snapshot_is_known_where_git_status_is_special(string shape)
    {
        using var repo = new GitFixture();
        switch (shape)
        {
            case "rm-cached":
                // A staged deletion; the file left on disk is untracked and not listed.
                repo.Git("rm", "-q", "--cached", "seed.txt");
                break;
            case "directory-to-file":
                // HEAD holds a directory where the index now holds a file.
                repo.Write("folder/inner.txt", "inner\n");
                repo.Git("add", "folder/inner.txt");
                repo.Git("commit", "-qm", "folder");
                repo.Git("rm", "-q", "-r", "--cached", "folder");
                Directory.Delete(Path.Combine(repo.Root, "folder"), recursive: true);
                repo.Write("folder", "now a file\n");
                repo.Git("add", "folder");
                break;
            case "intent-to-add":
                // A version 3 index: libgit2 declines and the tool reads through git.
                repo.Write("planned.txt", "planned\n");
                repo.Git("add", "-N", "planned.txt");
                break;
            case "index-version-4":
                repo.Write("seed.txt", "edited\n");
                repo.Git("update-index", "--index-version", "4");
                break;
        }
        var tool = SourceSnapshot.CaptureHead(repo.Root);
        tool.CaptureStatus.ShouldBe("known", shape);
        tool.DirtyFiles.ShouldNotBeNull(shape);
        tool.DirtyFiles!.Value.ShouldBeGreaterThan(0, shape);
        SourceSnapshot.CaptureHead(repo.Root).Fingerprint.ShouldBe(tool.Fingerprint, shape + ": stable across captures");
        if (shape == "rm-cached") tool.DirtyFiles.ShouldBe(1, "a staged deletion; the untracked copy is not listed");
    }

    [Test]
    public void assume_unchanged_edit_is_unknown() => HiddenIndexEditIsUnknown("--assume-unchanged", "--no-assume-unchanged");

    [Test]
    public void skip_worktree_edit_is_unknown() => HiddenIndexEditIsUnknown("--skip-worktree", "--no-skip-worktree");

    private static void HiddenIndexEditIsUnknown(string setFlag, string clearFlag)
    {
        using var repo = new GitFixture();
        var label = setFlag == "--assume-unchanged" ? "assume-unchanged-tool-hidden" : "skip-worktree-tool-hidden";
        void Capture(string status, string? code)
        {
            var tool = SourceSnapshot.CaptureHead(repo.Root);
            tool.CaptureStatus.ShouldBe(status, label);
            tool.ErrorCode.ShouldBe(code, label);
        }

        Capture("known", null); // Positive control.
        repo.Git("update-index", setFlag, "seed.txt");
        repo.Write("seed.txt", "hidden edit\n");
        repo.Git("status", "--porcelain=v1", "--", "seed.txt").ShouldBeEmpty("git-hides-edit");
        Capture("unknown", "indexed_path_hidden");
        repo.Git("update-index", clearFlag, "seed.txt");
        repo.Git("restore", "--worktree", "seed.txt");
        Capture("known", null); // Clearing the flag restores certification.
    }
    private sealed class GitFixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "c835-git-" + Guid.NewGuid().ToString("N"));

        // Round 9b: one seed shape for every test, built once per test process; each fixture is a private copy with
        // the template's file times (CheckpointFixtureRepoTemplate), so its index reads as right after the commit.
        public GitFixture() => CheckpointFixtureRepoTemplate.CloneOrBuild("c835-git-seed", Root, Seed);

        private static void Seed(string root)
        {
            string Git(params string[] args) => Run(CheckpointFixtureProcess.GitExecutable, root, args);
            void Write(string path, string value)
            {
                var full = Path.Combine(root, path);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, value);
            }
            Git("init", "-q");
            // Round 8a: no background `git maintenance run --auto` child after each fixture commit.
            File.AppendAllText(Path.Combine(root, ".git", "config"), "[maintenance]\n\tauto = false\n");
            Git("config", "user.name", "Checkpoint Test");
            Git("config", "user.email", "checkpoint@example.invalid");
            Git("config", "core.autocrlf", "false");
            Write(".gitignore", "bin/\nobj/\nbin-*/\n.antiphon/\n");
            Write("seed.txt", "seed\n");
            Write("bin-c835/tracked.txt", "tracked\n");
            Git("add", ".gitignore", "seed.txt");
            Git("add", "-f", "bin-c835/tracked.txt");
            Git("commit", "-qm", "seed");
        }

        public void Write(string path, string value)
        {
            var full = Path.Combine(Root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, value);
        }

        public string Git(params string[] args) => Run(CheckpointFixtureProcess.GitExecutable, Root, args);

        public static string Run(string fileName, string cwd, params string[] args)
        {
            using var process = new Process();
            process.StartInfo = new ProcessStartInfo(fileName)
            {
                WorkingDirectory = cwd,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (var arg in args) process.StartInfo.ArgumentList.Add(arg);
            process.Start();
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(30_000)) { process.Kill(true); throw new TimeoutException(fileName); }
            var output = stdout.GetAwaiter().GetResult();
            var error = stderr.GetAwaiter().GetResult();
            if (process.ExitCode != 0) throw new InvalidOperationException(fileName + " exit " + process.ExitCode + ": " + error);
            return output;
        }

        public void Dispose() => GitFixtureCleanup.Delete(Root);
    }
}
