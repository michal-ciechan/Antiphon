using System.Diagnostics;
using Antiphon.Checkpoints;
using Antiphon.HostCleanup.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

/// <summary>
/// The real tracked-path answerer behind checkpoint custody (CheckpointTrackedIndex over the process-wide, stamp-validated
/// TrackedIndexCache, group-110 round 36) against real git. It must ANSWER what it supports, with git's own answer (the
/// hardened query custody's git route runs: <c>ls-files -z --</c>, with <c>--icase-pathspecs</c> on Windows, which folds
/// ASCII only, the cache's rule), and must REFUSE each documented known limitation it can be shown here, never answer
/// "untracked" for it. Custody logic tests answer from InMemoryCheckpointGit; its fidelity to this answerer is
/// CheckpointGitFidelityTests.tracked_path_answers_alike. Every child (git, and cmd.exe making a junction) runs on
/// repositories and paths this fixture owns, so the class needs neither the strict lane nor the checkpoint-tool lane.
/// </summary>
[Category("Integration")]
// Git lane (group-110 round 7): its children are git and cmd.exe on repositories it owns; no build, no tool process and no test host, so it runs beside the checkpoint-tool lane.
[ParallelLimiter<CheckpointGitSpawnLimit>]
public sealed class SafeDeleteTrackedPathDifferentialTests : CheckpointTestBase
{
    private static readonly string[] Tracked =
        ["a.txt", "dir/b.txt", "dir/sub/c.txt", "dir.txt", "Mixed/Case.txt", "space dir/d.txt", "unicodé/e.txt", "ÄDir/É.txt"];

    private static readonly string[] Untracked = ["dir/untracked.txt", "dirx/f.txt", "bin-c/out.dll"];

    // Relative probe (forward slashes; "." segments and a trailing slash are canonicalised as custody's callers do) and
    // whether anything is tracked there.
    private static IEnumerable<(string Probe, bool Tracked)> Probes()
    {
        var windows = OperatingSystem.IsWindows();
        yield return ("", true);
        yield return ("a.txt", true);
        yield return ("dir", true);
        yield return ("dir/", true);
        yield return ("dir/sub", true);
        yield return ("dir/sub/c.txt", true);
        yield return ("dir/sub/../b.txt", true);
        yield return ("dir.txt", true);
        yield return ("dir/untracked.txt", false);
        yield return ("di", false);
        yield return ("dirx", false);
        yield return ("bin-c", false);
        yield return ("nope/deeper", false);
        yield return ("space dir", true);
        yield return ("unicodé", true);
        yield return ("Mixed", true);
        // ASCII case variants: NTFS opens them as the tracked file, so on Windows they are tracked (a refusal), as git's
        // --icase-pathspecs query says too. On Linux both are ordinal.
        yield return ("DIR", windows);
        yield return ("mixed/case.txt", windows);
        yield return ("MIXED", windows);
        yield return ("A.TXT", windows);
        yield return ("DIR/SUB/C.TXT", windows);
        // A non-ASCII case variant is not folded (owner decision 2026-12-17, a documented limitation), as git's ASCII-only
        // --icase-pathspecs does not fold it either. The exact spelling is tracked.
        yield return ("ÄDir/É.txt", true);
        yield return ("ädir/é.txt", false);
        yield return ("UNICODÉ", false);
    }

    [Test]
    public async Task supported_checkouts_answer_as_git_does()
    {
        var repo = Repository();
        Seed(repo, Tracked, Untracked);
        CheckpointFixtureProcess.Git(repo, new[] { "add", "--" }.Concat(Tracked).ToArray());
        var compared = 0;
        foreach (var (probe, tracked) in Probes())
        {
            var full = Canonical(repo, probe);
            var answer = CheckpointTrackedIndex.Instance.Tracked(repo, [full]);
            Console.WriteLine($"probe '{probe}' answer={answer}");
            answer.ShouldBe(new CheckpointTrackedAnswer(tracked, null), "answer for '" + probe + "'");
            GitLists(repo, full).ShouldBe(tracked, "git's answer for '" + probe + "'");
            compared++;
        }
        compared.ShouldBeGreaterThan(20);

        // Custody's decision is the same through the answerer and through the hardened git child (a supplied runner).
        var native = new CheckpointDelete(Native());
        var forced = new CheckpointDelete(ForcedGit());
        var untrackedRoots = new[] { "dir/untracked.txt", "dirx", "bin-c", "nope" }.Select(p => Canonical(repo, p)).ToArray();
        var withTracked = untrackedRoots.Append(Canonical(repo, "dir/sub")).ToArray();
        native.PreflightRoots(repo, untrackedRoots).ShouldBeNull();
        forced.PreflightRoots(repo, untrackedRoots).ShouldBeNull();
        native.PreflightRoots(repo, withTracked).ShouldBe("tracked");
        forced.PreflightRoots(repo, withTracked).ShouldBe("tracked");
        native.ExistingPathRefusal(Canonical(repo, "dir/sub/c.txt")).ShouldBe("tracked");
        forced.ExistingPathRefusal(Canonical(repo, "dir/sub/c.txt")).ShouldBe("tracked");
        native.ExistingPathRefusal(Canonical(repo, "bin-c")).ShouldBeNull();
        forced.ExistingPathRefusal(Canonical(repo, "bin-c")).ShouldBeNull();
        if (OperatingSystem.IsWindows())
        {
            native.PreflightRoots(repo, [Canonical(repo, "SRC-NOT-THERE"), Canonical(repo, "Dir/B.TXT")]).ShouldBe("tracked");
            forced.PreflightRoots(repo, [Canonical(repo, "Dir/B.TXT")]).ShouldBe("tracked");
        }
        // A path outside the checkout as spelled is refused, never answered.
        CheckpointTrackedIndex.Instance.Tracked(repo, [Path.GetDirectoryName(repo)!]).Refusal
            .ShouldBe("tracked-index-refused: outside-checkout");
        await Task.CompletedTask;
    }

    [Test]
    public async Task index_layouts_git_lists_are_answered_from_the_index()
    {
        // No index yet: git lists nothing, and neither does the cache.
        var empty = Repository();
        Answer(empty, "x").ShouldBe(CheckpointTrackedAnswer.No);
        GitLists(empty, Path.Combine(empty, "x")).ShouldBeFalse();

        // A linked worktree (its .git is a file naming the git directory), and the same worktree renamed on disk.
        var main = Repository();
        Seed(main, ["a.txt", "dir/b.txt"], []);
        CheckpointFixtureProcess.Git(main, "add", "--", ".");
        Commit(main);
        var linked = Path.Combine(TempDir(), "linked");
        CheckpointFixtureProcess.Git(main, "worktree", "add", "-q", "--detach", linked, "HEAD");
        Answer(linked, "dir").ShouldBe(CheckpointTrackedAnswer.Yes);
        GitLists(linked, Path.Combine(linked, "dir")).ShouldBeTrue();
        var moved = Path.Combine(TempDir(), "moved");
        Directory.Move(linked, moved);
        Answer(moved, "dir").ShouldBe(CheckpointTrackedAnswer.Yes, "a renamed linked worktree reads its own index");
        Answer(moved, "nope").ShouldBe(CheckpointTrackedAnswer.No);

        // Index versions 3 (skip-worktree, intent-to-add) and 4 (prefix-compressed names), a skipped checksum, an
        // unmerged path and a gitlink: each listed by git, each answered alike.
        foreach (var (name, repo) in new[]
                 {
                     ("v4", Layout(["update-index", "--index-version", "4"])),
                     ("v3", Layout(["update-index", "--skip-worktree", "a.txt"])),
                     ("skip-hash", Layout(["-c", "index.skipHash=true", "update-index", "--add", "--", "dir/b.txt"])),
                     ("conflict", Conflicted()),
                     ("gitlink", WithGitlink()),
                 })
        {
            foreach (var probe in new[] { "a.txt", "dir", "nested", "zzz" })
            {
                var full = Path.Combine(repo, probe);
                Answer(repo, probe).ShouldBe(new CheckpointTrackedAnswer(GitLists(repo, full), null), name + " " + probe);
            }
        }
        await Task.CompletedTask;
    }

    [Test]
    public async Task the_cache_reloads_after_the_index_changes_and_reuses_it_otherwise()
    {
        var repo = Repository();
        Seed(repo, ["a.txt", "later.txt"], []);
        CheckpointFixtureProcess.Git(repo, "add", "--", "a.txt");
        Answer(repo, "later.txt").ShouldBe(CheckpointTrackedAnswer.No);
        var loads = CheckpointTrackedIndex.Loads;
        Answer(repo, "a.txt").ShouldBe(CheckpointTrackedAnswer.Yes);
        if (OperatingSystem.IsWindows())
            CheckpointTrackedIndex.Loads.ShouldBe(loads, "an unchanged index is reused (file id, size and times agree)");

        CheckpointFixtureProcess.Git(repo, "add", "--", "later.txt");
        Answer(repo, "later.txt").ShouldBe(CheckpointTrackedAnswer.Yes, "git add between two lookups is seen at once");
        CheckpointFixtureProcess.Git(repo, "rm", "-q", "--cached", "--", "later.txt");
        Answer(repo, "later.txt").ShouldBe(CheckpointTrackedAnswer.No);
        // A same-size rewrite (the index git writes after `update-index --chmod` keeps every length) is a new file.
        var before = CheckpointTrackedIndex.Loads;
        CheckpointFixtureProcess.Git(repo, "update-index", "--chmod=+x", "--", "a.txt");
        Answer(repo, "a.txt").ShouldBe(CheckpointTrackedAnswer.Yes);
        CheckpointTrackedIndex.Loads.ShouldBeGreaterThan(before, "the rewritten index was loaded again");

        // A rewrite whose last-write time is put back is still a new file (moved here from the chunk's OutputCleanupTests).
        var index = Path.Combine(repo, ".git", "index");
        var timestamp = File.GetLastWriteTimeUtc(index);
        Seed(repo, ["bin-owned/keep.txt"], []);
        Answer(repo, "bin-owned").ShouldBe(CheckpointTrackedAnswer.No);
        CheckpointFixtureProcess.Git(repo, "add", "--", "bin-owned/keep.txt");
        File.SetLastWriteTimeUtc(index, timestamp);
        Answer(repo, "bin-owned").ShouldBe(CheckpointTrackedAnswer.Yes, "the restored timestamp does not hide the new index");
        new CheckpointDelete(Native()).PreflightRoots(repo, [Path.Combine(repo, "bin-owned", "keep.txt")]).ShouldBe("tracked");

        // A split index made later is refused at once, though the split file is all that changed beside the index.
        CheckpointFixtureProcess.Git(repo, "update-index", "--split-index");
        Answer(repo, "a.txt").Refusal.ShouldBe("tracked-index-refused: split-index");
        await Task.CompletedTask;
    }

    [Test]
    public async Task on_linux_an_index_changed_within_two_seconds_is_reloaded_until_it_ages()
    {
        if (!OperatingSystem.IsLinux()) Skip.Test("the Linux age rule (an inode can be reused at once); NTFS trusts its file id");
        var repo = Repository();
        Seed(repo, ["a.txt", "b.txt"], []);
        CheckpointFixtureProcess.Git(repo, "add", "--", "a.txt");
        Answer(repo, "a.txt").ShouldBe(CheckpointTrackedAnswer.Yes);
        // Just written (ctime within two seconds of the load): every lookup reloads, so a rewrite that keeps the inode,
        // the size and the last-write time inside one timestamp tick cannot be missed.
        var loads = CheckpointTrackedIndex.Loads;
        Answer(repo, "a.txt").ShouldBe(CheckpointTrackedAnswer.Yes);
        CheckpointTrackedIndex.Loads.ShouldBeGreaterThan(loads, "an index changed within two seconds is not reused");

        // An in-place rewrite (same inode) with its last-write time put back is seen at once.
        var index = Path.Combine(repo, ".git", "index");
        var before = File.ReadAllBytes(index);
        var written = File.GetLastWriteTimeUtc(index);
        CheckpointFixtureProcess.Git(repo, "add", "--", "b.txt");
        var after = File.ReadAllBytes(index);
        CheckpointFixtureProcess.Git(repo, "rm", "-q", "--cached", "--", "b.txt");
        Answer(repo, "b.txt").ShouldBe(CheckpointTrackedAnswer.No);
        using (var stream = new FileStream(index, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            stream.SetLength(0);
            stream.Write(after);
        }
        File.SetLastWriteTimeUtc(index, written);
        Answer(repo, "b.txt").ShouldBe(CheckpointTrackedAnswer.Yes, "the rewritten index is read again");
        before.Length.ShouldBeLessThan(after.Length);

        // Aged past two seconds since its last change: the next load is kept and reused.
        await Task.Delay(TimeSpan.FromSeconds(2.2));
        Answer(repo, "b.txt").ShouldBe(CheckpointTrackedAnswer.Yes);
        loads = CheckpointTrackedIndex.Loads;
        Answer(repo, "b.txt").ShouldBe(CheckpointTrackedAnswer.Yes);
        Answer(repo, "a.txt").ShouldBe(CheckpointTrackedAnswer.Yes);
        CheckpointTrackedIndex.Loads.ShouldBe(loads, "an aged, unchanged index is reused");
    }

    [Test]
    public async Task known_limitations_are_refused_never_answered()
    {
        Refuses(Layout(["update-index", "--split-index"]), "split-index");
        Refuses(Sparse(), "sparse-index");
        Refuses(Layout(["config", "core.bare", "true"]), "bare");
        Refuses(Layout(["config", "core.worktree", "."]), "core-worktree");
        var partial = Layout(["config", "core.repositoryformatversion", "1"]);
        CheckpointFixtureProcess.Git(partial, "config", "extensions.partialclone", "origin");
        Refuses(partial, "open LibGit2SharpException: unsupported extension name extensions.partialclone");
        Refuses(BadChecksum(), "index-checksum");
        Refuses(BadName(), "index-name");
        Refuses(WithExtension("abcd"u8), "index-extension");
        Answer(WithExtension("ABCD"u8), "a.txt").ShouldBe(CheckpointTrackedAnswer.Yes, "an optional (upper-case) extension is skipped");
        var zero = Layout(["status", "--short"]);
        File.WriteAllBytes(Path.Combine(zero, ".git", "index"), []);
        Refuses(zero, "index-size");
        // A .git file naming another checkout's git directory: libgit2's work tree is that checkout, not this one.
        var other = Layout(["status", "--short"]);
        var borrower = Path.Combine(TempDir(), "borrower");
        Directory.CreateDirectory(borrower);
        File.WriteAllText(Path.Combine(borrower, ".git"), "gitdir: " + Path.Combine(other, ".git").Replace('\\', '/') + "\n");
        Refuses(borrower, "work-tree-mismatch");
        // An object format or ref store this git can make, when it can.
        if (TryRepository(["init", "-q", "--object-format=sha256"]) is { } sha256)
            Answer(sha256, "a.txt").Refusal.ShouldStartWith("tracked-index-refused: ", customMessage: "sha256");
        if (TryRepository(["init", "-q", "--ref-format=reftable"]) is { } reftable)
            Answer(reftable, "a.txt").Refusal.ShouldStartWith("tracked-index-refused: ", customMessage: "reftable");

        // Custody refuses on each: the refusal is its reason, the path stays.
        var split = Layout(["update-index", "--split-index"]);
        new CheckpointDelete(Native()).PreflightRoots(split, [Path.Combine(split, "zzz")])
            .ShouldBe("tracked-index-refused: split-index");
        await Task.CompletedTask;
    }

    [Test]
    public async Task a_stamp_or_read_that_fails_refuses_and_a_long_path_is_answered()
    {
        // A checkout whose index name reaches past MAX_PATH: every checkout length up to and past the limit is answered
        // or refused (libgit2 refuses a repository path without room for its longest name), never read as "no index"
        // (untracked) because a plain CreateFileW could not take the index name: the stamps go through \\?\.
        var repo = Layout(["status", "--short"]);
        var prefix = Path.Combine(TempDir(), new string('d', 60));
        Directory.CreateDirectory(prefix);
        var answered = 0;
        for (var length = prefix.Length + 2; length <= 265; length += 3)
        {
            var moved = Path.Combine(prefix, new string('r', length - prefix.Length - 1));
            Directory.Move(repo, moved);
            repo = moved;
            var answer = Answer(moved, "a.txt");
            answer.ShouldNotBe(CheckpointTrackedAnswer.No, "checkout length " + length + " is never untracked");
            if (answer.Tracked) answered++;
            Answer(moved, "zzz").Tracked.ShouldBeFalse("checkout length " + length);
        }
        answered.ShouldBeGreaterThan(0, "the shorter lengths are answered");

        // A linked worktree whose own git directory (and its index) lies past MAX_PATH under a short checkout and common
        // directory: answered from that index (or refused), never untracked.
        var main = Layout(["status", "--short"]);
        CheckpointFixtureProcess.Git(main, "-c", "user.name=checkpoint", "-c", "user.email=checkpoint@example.invalid",
            "-c", "commit.gpgsign=false", "commit", "-q", "--no-verify", "-m", "fixture");
        var linked = Path.Combine(TempDir(), "wt");
        CheckpointFixtureProcess.Git(main, "worktree", "add", "-q", linked);
        var admin = Path.Combine(main, ".git", "worktrees", "wt");
        var longAdmin = Path.Combine(main, ".git", "worktrees", new string('w', Math.Max(1, 262 - admin.Length)));
        Directory.Move(admin, longAdmin);
        File.SetAttributes(Path.Combine(linked, ".git"), FileAttributes.Normal);
        File.WriteAllText(Path.Combine(linked, ".git"), "gitdir: " + longAdmin.Replace('\\', '/') + "\n");
        Path.Combine(longAdmin, "index").Length.ShouldBeGreaterThan(260);
        Answer(linked, "a.txt").ShouldNotBe(CheckpointTrackedAnswer.No, "a linked worktree index past MAX_PATH is never untracked");

        // An index git holds open without sharing: the stamp is read, the read fails, the question is refused.
        var locked = Layout(["status", "--short"]);
        using (new FileStream(Path.Combine(locked, ".git", "index"), FileMode.Open, FileAccess.Read, FileShare.None))
            Answer(locked, "a.txt").Refusal.ShouldStartWith("tracked-index-refused: open IOException: ");
        Answer(locked, "a.txt").ShouldBe(CheckpointTrackedAnswer.Yes, "released, it is loaded again");

        // An index CreateFileW cannot open while its folder lists as usual (Windows: SYNCHRONIZE denied on the file; the
        // folder's list right still grants its attributes, so only that right is denied): a stamp error, refused, never
        // "no index".
        if (OperatingSystem.IsWindows())
        {
            var denied = Layout(["status", "--short"]);
            using (DenySynchronize(Path.Combine(denied, ".git", "index")))
                Refuses(denied, "stamp index error 5");
            Answer(denied, "a.txt").ShouldBe(CheckpointTrackedAnswer.Yes, "restored, it is loaded again");
        }

        // The answerer itself failing: custody refuses with the failure's type.
        var throwing = new CheckpointCleanupContext(new CheckpointNativeIo(), new CheckpointNativeGitRunner(), trackedPaths: new ThrowingAnswerer());
        var plain = Layout(["status", "--short"]);
        new CheckpointDelete(throwing).PreflightRoots(plain, [Path.Combine(plain, "zzz")])
            .ShouldBe("tracked-index-refused: error InvalidOperationException");
        await Task.CompletedTask;
    }

    [Test]
    public async Task the_cache_holds_a_bounded_number_of_checkouts()
    {
        var template = Layout(["status", "--short"]);
        var first = Copy(template, "c-first");
        Answer(first, "a.txt").ShouldBe(CheckpointTrackedAnswer.Yes);
        for (var i = 0; i < CheckpointTrackedIndex.CacheCapacity; i++)
            Answer(Copy(template, "c" + i.ToString(System.Globalization.CultureInfo.InvariantCulture)), "a.txt").ShouldBe(CheckpointTrackedAnswer.Yes);
        CheckpointTrackedIndex.Cached.ShouldBeLessThanOrEqualTo(CheckpointTrackedIndex.CacheCapacity);
        var loads = CheckpointTrackedIndex.Loads;
        Answer(first, "a.txt").ShouldBe(CheckpointTrackedAnswer.Yes);
        CheckpointTrackedIndex.Loads.ShouldBeGreaterThan(loads, "the least recently used checkout was dropped and reloads");
        await Task.CompletedTask;

        string Copy(string source, string name)
        {
            var target = Path.Combine(TempDir(), name);
            foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(source, directory)));
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var to = Path.Combine(target, Path.GetRelativePath(source, file));
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Copy(file, to);
            }
            return target;
        }
    }

    private sealed class ThrowingAnswerer : ICheckpointTrackedPaths
    {
        public CheckpointTrackedAnswer Tracked(string owner, IReadOnlyCollection<string> fullPaths, IReadOnlyCollection<string>? exactPaths = null) =>
            throw new InvalidOperationException("answerer failed");
    }

    // An explicit SYNCHRONIZE deny for the current user (FileSystemAccessRule will not express one), put first in the
    // file's DACL; the original DACL is restored on dispose.
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static IDisposable DenySynchronize(string path)
    {
        var file = new FileInfo(path);
        var security = file.GetAccessControl();
        var original = security.GetSecurityDescriptorSddlForm(System.Security.AccessControl.AccessControlSections.Access);
        var user = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
        var at = original.IndexOf('(', original.IndexOf("D:", StringComparison.Ordinal));
        security.SetSecurityDescriptorSddlForm(original.Insert(at, "(D;;0x100000;;;" + user + ")"),
            System.Security.AccessControl.AccessControlSections.Access);
        file.SetAccessControl(security);
        return new Undo(() =>
        {
            var restore = file.GetAccessControl();
            restore.SetSecurityDescriptorSddlForm(original, System.Security.AccessControl.AccessControlSections.Access);
            file.SetAccessControl(restore);
        });
    }

    private sealed class Undo(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }

    [Test]
    public async Task a_write_asks_its_missing_ancestors_for_an_exact_entry_on_both_routes()
    {
        // Tracked a/b and a/x, both deleted with their folder: a write to a/b/c is refused (a/b is a tracked file); a
        // write to a/y/z is not (a holds the unrelated tracked a/x, which an exact ancestor match does not count).
        var repo = Repository();
        Seed(repo, ["a/b", "a/x"], []);
        CheckpointFixtureProcess.Git(repo, "add", "--", ".");
        Directory.Delete(Path.Combine(repo, "a"), recursive: true);
        foreach (var (name, context) in new[] { ("index", Native()), ("git", ForcedGit()) })
        {
            var write = new CheckpointWrite(context);
            write.Text(Path.Combine(repo, "a", "b", "c"), "x", write.Under(repo)).ShouldBe("tracked", name);
            Directory.Exists(Path.Combine(repo, "a")).ShouldBeFalse(name);
            write.Text(Path.Combine(repo, "a", "y", "z"), "x", write.Under(repo)).ShouldBeNull(name);
            File.Exists(Path.Combine(repo, "a", "y", "z")).ShouldBeTrue(name);
            Directory.Delete(Path.Combine(repo, "a"), recursive: true);
        }
        await Task.CompletedTask;
    }

    [Test]
    public async Task custom_git_and_test_seams_keep_the_git_route()
    {
        var repo = Repository();
        Seed(repo, ["a.txt"], ["b.txt"]);
        CheckpointFixtureProcess.Git(repo, "add", "--", "a.txt");
        Native().TrackedPaths.ShouldBe(CheckpointTrackedIndex.Instance);
        ForcedGit().TrackedPaths.ShouldBeNull("a supplied git runner is asked instead");
        new CheckpointCleanupContext(new ForwardingNativeIo(), new CheckpointNativeGitRunner()).TrackedPaths
            .ShouldBeNull("a modelled filesystem is not what the index describes");
        // A custom executable is always git's, whatever the context carries: a counting runner sees the ls-files.
        var asked = 0;
        var counting = new CheckpointCleanupContext(new CheckpointNativeIo(), new CheckpointNativeGitRunner((start, timeout, git) =>
        {
            if (start.ArgumentList.Contains("ls-files")) Interlocked.Increment(ref asked);
            return CheckpointProcessRunner.Run(start, timeout, git: git);
        }), trackedPaths: CheckpointTrackedIndex.Instance);
        new CheckpointDelete(counting).PreflightRoots(repo, [Path.Combine(repo, "a.txt")], "git").ShouldBe("tracked");
        asked.ShouldBe(1);
        new CheckpointDelete(counting).PreflightRoots(repo, [Path.Combine(repo, "b.txt")]).ShouldBeNull();
        asked.ShouldBe(1, "without a custom executable the supplied answerer answers");

        // Group-110 round 37: a test's flow answerer (CustodyCheckouts) moves only the real cache's questions. Inside
        // it a custom executable is still git's (a.txt is tracked though the model's index is empty), a supplied git
        // runner keeps the git route, and the model is never asked for either.
        using (var flow = CustodyCheckouts.Answer())
        {
            flow.Model(repo);
            Native().TrackedPaths.ShouldBeSameAs(flow);
            ForcedGit().TrackedPaths.ShouldBeNull("a supplied git runner is asked instead, inside a flow answerer too");
            new CheckpointDelete(Native()).PreflightRoots(repo, [Path.Combine(repo, "a.txt")], "git").ShouldBe("tracked");
            flow.Questions.ShouldBe(0);
            new CheckpointDelete(Native()).PreflightRoots(repo, [Path.Combine(repo, "a.txt")]).ShouldBeNull("the empty model answers");
            flow.Questions.ShouldBe(1);
        }
        Native().TrackedPaths.ShouldBe(CheckpointTrackedIndex.Instance);
        await Task.CompletedTask;
    }

    private static CheckpointTrackedAnswer Answer(string repo, string relative) =>
        CheckpointTrackedIndex.Instance.Tracked(repo, [Canonical(repo, relative)]);

    private static void Refuses(string repo, string reason) =>
        Answer(repo, "a.txt").ShouldBe(CheckpointTrackedAnswer.Refused("tracked-index-refused: " + reason), repo);

    private string Layout(string[] change)
    {
        var repo = Repository();
        Seed(repo, ["a.txt", "dir/b.txt"], []);
        CheckpointFixtureProcess.Git(repo, "add", "--", ".");
        CheckpointFixtureProcess.Git(repo, change);
        return repo;
    }

    private string? TryRepository(string[] init)
    {
        var repo = Path.Combine(TempDir(), "repo");
        Directory.CreateDirectory(repo);
        var made = CheckpointFixtureProcess.Run(CheckpointFixtureProcess.CreateGitStartInfo(repo, null, init), 30_000);
        if (made.Exit != 0)
        {
            Console.WriteLine("not constructible here: git " + string.Join(' ', init) + ": " + made.Stderr.Trim());
            return null;
        }
        Seed(repo, ["a.txt"], []);
        CheckpointFixtureProcess.Git(repo, "add", "--", ".");
        return repo;
    }

    private string Sparse()
    {
        var repo = Layout(["status", "--short"]);
        Seed(repo, ["other/c.txt"], []);
        CheckpointFixtureProcess.Git(repo, "add", "--", ".");
        Commit(repo);
        CheckpointFixtureProcess.Git(repo, "sparse-checkout", "init", "--cone", "--sparse-index");
        CheckpointFixtureProcess.Git(repo, "sparse-checkout", "set", "dir");
        return repo;
    }

    private string BadChecksum()
    {
        var repo = Layout(["status", "--short"]);
        var index = Path.Combine(repo, ".git", "index");
        var bytes = File.ReadAllBytes(index);
        bytes[^1] ^= 0xFF;
        File.WriteAllBytes(index, bytes);
        return repo;
    }

    // An empty extension block with the given signature appended after the entries, with a checksum that holds.
    private string WithExtension(ReadOnlySpan<byte> signature)
    {
        var repo = Layout(["status", "--short"]);
        var index = Path.Combine(repo, ".git", "index");
        var bytes = File.ReadAllBytes(index);
        var body = bytes.AsSpan(0, bytes.Length - 20).ToArray();
        var grown = new byte[body.Length + 8 + 20];
        body.CopyTo(grown, 0);
        signature.CopyTo(grown.AsSpan(body.Length));
        System.Security.Cryptography.SHA1.HashData(grown.AsSpan(0, body.Length + 8)).CopyTo(grown.AsSpan(body.Length + 8));
        File.WriteAllBytes(index, grown);
        return repo;
    }

    // "a.txt" renamed to "../ab" in the index bytes (same length), with a checksum that holds: an entry git refuses.
    private string BadName()
    {
        var repo = Layout(["status", "--short"]);
        var index = Path.Combine(repo, ".git", "index");
        var bytes = File.ReadAllBytes(index);
        var at = bytes.AsSpan().IndexOf("a.txt\0"u8);
        at.ShouldBeGreaterThan(0);
        "../ab"u8.CopyTo(bytes.AsSpan(at));
        System.Security.Cryptography.SHA1.HashData(bytes.AsSpan(0, bytes.Length - 20)).CopyTo(bytes.AsSpan(bytes.Length - 20));
        File.WriteAllBytes(index, bytes);
        return repo;
    }

    private string Conflicted()
    {
        var repo = Repository();
        Seed(repo, ["a.txt"], []);
        CheckpointFixtureProcess.Git(repo, "add", "--", ".");
        Commit(repo);
        CheckpointFixtureProcess.Git(repo, "checkout", "-q", "-b", "side");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "side\n");
        Commit(repo, "-a");
        CheckpointFixtureProcess.Git(repo, "checkout", "-q", "main");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "main\n");
        Commit(repo, "-a");
        var merge = CheckpointFixtureProcess.Run(CheckpointFixtureProcess.CreateGitStartInfo(repo, null,
            "-c", "user.name=checkpoint", "-c", "user.email=checkpoint@example.invalid", "merge", "-q", "side"), 30_000);
        merge.Exit.ShouldNotBe(0, "the fixture merge must stop on a conflict");
        return repo;
    }

    private string WithGitlink()
    {
        var repo = Repository();
        Seed(repo, ["a.txt"], []);
        var nested = Path.Combine(repo, "nested");
        Directory.CreateDirectory(nested);
        CheckpointFixtureProcess.Git(nested, "init", "-q", "-b", "main");
        Seed(nested, ["inner.txt"], []);
        CheckpointFixtureProcess.Git(nested, "add", "--", ".");
        Commit(nested);
        CheckpointFixtureProcess.Git(repo, "add", "--", ".");
        return repo;
    }

    private string Repository()
    {
        var repo = Path.Combine(TempDir(), "repo");
        Directory.CreateDirectory(repo);
        CheckpointFixtureProcess.Git(repo, "init", "-q", "-b", "main");
        return repo;
    }

    private static void Seed(string repo, IEnumerable<string> tracked, IEnumerable<string> untracked)
    {
        foreach (var relative in tracked.Concat(untracked))
        {
            var path = Path.Combine(repo, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, relative + "\n");
        }
    }

    private static void Commit(string repo, string? all = null)
    {
        var args = new List<string> { "-c", "user.name=checkpoint", "-c", "user.email=checkpoint@example.invalid",
            "-c", "commit.gpgsign=false", "commit", "-q", "--no-verify", "-m", "fixture" };
        if (all is not null) args.Add(all);
        CheckpointFixtureProcess.Git(repo, args.ToArray());
    }

    // Custody's callers pass GetFullPath without a trailing separator.
    private static string Canonical(string repo, string relative) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(repo, relative.Replace('/', Path.DirectorySeparatorChar))))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    // The same child custody's git route starts (CheckpointDelete.LsFiles): hardened, at the checkout,
    // `ls-files -z -- <full>`, with --icase-pathspecs on Windows.
    private static bool GitLists(string repo, string full)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = repo };
        string[] query = OperatingSystem.IsWindows()
            ? ["-C", repo, "--icase-pathspecs", "ls-files", "-z", "--", full]
            : ["-C", repo, "ls-files", "-z", "--", full];
        new CheckpointDelete(Native()).LsFiles(repo).Append(full).ShouldBe(query, "custody's own query");
        foreach (var argument in query) start.ArgumentList.Add(argument);
        start.Environment.Remove("GIT_LITERAL_PATHSPECS");
        var result = CheckpointProcessRunner.Run(start, 30_000, git: true);
        result.TimedOut.ShouldBeFalse();
        result.Exit.ShouldBe(0, result.Stderr);
        return result.Stdout.Length != 0;
    }

    private static CheckpointCleanupContext Native() => new(new CheckpointNativeIo(), new CheckpointNativeGitRunner());

    private static CheckpointCleanupContext ForcedGit() => new(new CheckpointNativeIo(),
        new CheckpointNativeGitRunner((start, timeout, git) => CheckpointProcessRunner.Run(start, timeout, git: git)));
}
