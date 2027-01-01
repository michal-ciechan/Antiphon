using System.Diagnostics;
using Antiphon.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

/// <summary>
/// The head source mode's in-process reading (Antiphon.GitInProcess.WorkTreeHeadState) against its git
/// reading, on real repositories: the same observation (status, refusal code, HEAD, dirty count, fingerprint and
/// worktree root) in every state, read in process where the shape allows it and through git where it declines. Each
/// scenario names which: no <c>Decline</c> (no git read ran), or the decline reason it must give.
/// </summary>
[Category("Integration")]
[Category("C835")]
// Git lane (group-110 round 7): its children are git on repositories it owns and its read probes are AsyncLocal; no build, no tool process and no test host, so it runs beside the checkpoint-tool lane.
[ParallelLimiter<CheckpointGitSpawnLimit>]
public sealed class CheckpointHeadSourceInProcessTests
{
    private sealed record Scenario(string Name, Action<Repo> Arrange, string? Decline = null, string? Code = null,
        int? Dirty = null, bool UnixOnly = false, Func<Repo, string>? From = null);

    private static readonly Scenario[] Scenarios =
    [
        // Right after the fixture commit every entry is racy (same second as the index): checked by content. The
        // repository is a time-preserving copy of the seed template, so on Windows that stays true in the copy.
        new("clean", _ => { }, Dirty: 0),
        new("clean-settled", r => r.Settle(), Dirty: 0),
        // Deterministic racy-clean: an entry in the index file's own second, earlier by nanoseconds, unchanged.
        new("racy-same-second-clean", r => r.RacySameSecond(edit: false), Dirty: 0),
        new("modified", r => r.Write("seed.txt", "edited\n"), Dirty: 1),
        new("modified-same-size-settled", r => { r.Settle(); r.Write("seed.txt", "SEED\n"); }, Dirty: 1),
        new("staged", r => { r.Write("seed.txt", "staged\n"); r.Git("add", "seed.txt"); }, Dirty: 1),
        new("staged-and-modified", r => { r.Write("seed.txt", "staged\n"); r.Git("add", "seed.txt"); r.Write("seed.txt", "again\n"); }, Dirty: 1),
        new("staged-then-reverted", r => { r.Write("seed.txt", "staged\n"); r.Git("add", "seed.txt"); r.Write("seed.txt", "seed\n"); }, Dirty: 1),
        new("deleted", r => File.Delete(r.Full("seed.txt")), Dirty: 1),
        new("removed-from-index", r => r.Git("rm", "-q", "--cached", "seed.txt"), Dirty: 1),
        new("staged-new", r => { r.Write("new.txt", "new\n"); r.Git("add", "new.txt"); }, Dirty: 1),
        new("untracked-only", r => r.Write("loose.txt", "loose\n"), Dirty: 0),
        new("ignored-output", r => r.Write("bin-x/out.txt", "out\n"), Dirty: 0),
        new("tracked-output-edit", r => r.Write("bin-x/tracked.txt", "changed\n"), Dirty: 1),
        new("detached-head", r => r.Git("checkout", "-q", "--detach"), Dirty: 0),
        new("nested-repository", r =>
        {
            Directory.CreateDirectory(r.Full("inner"));
            Run(r.Full("inner"), "init", "-q");
            File.WriteAllText(r.Full("inner/x.txt"), "x\n");
            Run(r.Full("inner"), "add", "x.txt");
            Run(r.Full("inner"), "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-qm", "inner");
        }, Dirty: 0),
        new("autocrlf-settled-clean", r => r.AutoCrlf(edit: false), Dirty: 0),
        new("autocrlf-settled-edit", r => r.AutoCrlf(edit: true), Dirty: 1),
        // A racy entry holding CRLF is checked through the conversion: as every file a Windows checkout has just written.
        new("autocrlf-racy", r => r.RacyCrlf(), Dirty: 0),
        new("text-auto-racy", r => r.CommitRacy((".gitattributes", "* text=auto eol=crlf\n"), ("crlf.txt", "one\r\ntwo\r\n")), Dirty: 0),
        // The same bytes where nothing converts them any more: git lists the file.
        new("autocrlf-racy-switched-off", r => { r.RacyCrlf(); r.Git("config", "core.autocrlf", "false"); },
            Decline: "racy crlf.txt", Dirty: 1),
        new("autocrlf-racy-edit", r => r.RacyCrlf(edit: "one\r\nTWO\r\n"),
            Decline: OperatingSystem.IsWindows() ? "racy crlf.txt" : null, Dirty: 1),
        // Bytes no checkout writes: git's to compare.
        new("autocrlf-racy-mixed", r => r.RacyCrlf("one\r\ntwo\n"), Decline: "racy crlf.txt", Dirty: 0),
        new("committed-crlf-racy", r => r.CommitRacy(("crlf.txt", "one\r\ntwo\r\n")), Decline: "racy crlf.txt", Dirty: 0),
        // git's accepted racy divergence (LibGit2VsGitWorkingTreeVerdictTests): a same-size edit whose mtime is put
        // back inside the index's own second, earlier by nanoseconds. On Windows libgit2 trusts the stat and git
        // re-reads it (dirty), so the content check declines; on Linux libgit2 already sees the edit (ctime), as
        // that verdict test's same-size-edit-mtime-restored-* scenarios are Windows-only.
        new("racy-same-second-edit", r => r.RacySameSecond(edit: true),
            Decline: OperatingSystem.IsWindows() ? "racy s.txt" : null, Dirty: OperatingSystem.IsWindows() ? 1 : null),
        // ident: libgit2 applies it as git does once settled; a racy $Id file is not hashed raw.
        new("ident-settled", r => { r.Ident(); r.Settle(); }, Dirty: 0),
        new("ident-racy", r => r.Ident(), Decline: "racy id.txt", Dirty: 0),
        // A conversion libgit2 lacks leaves the status to git, whatever it matches.
        new("filter-attribute", r => r.CommitAttributes("*.bin filter=fixture\n"), Decline: "status conversion:", Dirty: 0),
        new("working-tree-encoding", r => r.CommitAttributes("*.u16 working-tree-encoding=UTF-16\n"), Decline: "status conversion:", Dirty: 0),
        // git diff --quiet calls a stat-only change different without auto-refresh; no status shows it.
        new("diff-auto-refresh-off", r =>
        {
            r.Settle();
            r.Git("config", "diff.autoRefreshIndex", "false");
            File.SetLastWriteTimeUtc(r.Full("seed.txt"), DateTime.UtcNow.AddMinutes(-5));
        }, Decline: "diff.autoRefreshIndex", Dirty: 1),
        new("assume-unchanged-edit", r =>
        {
            r.Git("update-index", "--assume-unchanged", "seed.txt");
            r.Write("seed.txt", "hidden\n");
        }, Code: "indexed_path_hidden"),
        new("assume-unchanged-clean", r => r.Git("update-index", "--assume-unchanged", "seed.txt"), Code: "indexed_path_hidden"),
        // A version 3 or 4 index, or a gitlink: ls-files -v is git's.
        new("skip-worktree", r => r.Git("update-index", "--skip-worktree", "seed.txt"), Decline: "index-flags", Code: "indexed_path_hidden"),
        new("intent-to-add", r => { r.Write("planned.txt", "p\n"); r.Git("add", "-N", "planned.txt"); }, Decline: "index-flags", Dirty: 1),
        new("index-version-4", r => { r.Write("seed.txt", "edited\n"); r.Git("update-index", "--index-version", "4"); }, Decline: "index-flags", Dirty: 1),
        new("submodule-gitlink", r => r.Git("update-index", "--add", "--cacheinfo", "160000," + r.Head + ",sub"), Decline: "index-flags"),
        // git pairs an added and a deleted path as a rename unless --no-renames; the in-process listing declines.
        new("staged-rename", r => r.Git("mv", "seed.txt", "renamed.txt"), Decline: "status listing", Dirty: 2),
        new("unmerged", r => r.Conflict(), Decline: "index-tag M"),
        new("executable-bit", r =>
        {
            r.Git("config", "core.filemode", "true");
            File.SetUnixFileMode(r.Full("seed.txt"), File.GetUnixFileMode(r.Full("seed.txt")) | UnixFileMode.UserExecute);
        }, Dirty: 1, UnixOnly: true),
        new("symlink-retargeted", r =>
        {
            File.CreateSymbolicLink(r.Full("link"), "seed.txt");
            r.Git("add", "link");
            r.Git("commit", "-qm", "link");
            r.Settle();
            File.Delete(r.Full("link"));
            File.CreateSymbolicLink(r.Full("link"), ".gitignore");
        }, Dirty: 1, UnixOnly: true),
        new("file-to-symlink", r =>
        {
            r.Settle();
            File.Delete(r.Full("seed.txt"));
            File.CreateSymbolicLink(r.Full("seed.txt"), ".gitignore");
        }, Dirty: 1, UnixOnly: true),
        // A subdirectory is git's to discover: the whole reading declines to git.
        new("from-subdirectory", r => r.Write("nested/x.txt", "x\n"), Decline: "toplevel", Dirty: 0, From: r => r.Full("nested")),
    ];

    // Group-110 round 7: the scenarios run in a few groups, not one test each. One test per scenario queued 37
    // waiters on the git lane, more than TUnit's worker pool has room for beside the checkpoint-tool lane, so that
    // lane sat idle while they drained. Each group still runs every one of its scenarios, each on its own repository,
    // and names every scenario that failed.
    private const int ScenarioGroups = 6;

    public static IEnumerable<int> ScenarioGroupIndexes() => Enumerable.Range(0, ScenarioGroups);

    [Test]
    public void scenario_groups_cover_every_scenario_once()
    {
        Scenarios.Select(s => s.Name).Distinct().Count().ShouldBe(Scenarios.Length, "scenario names are unique");
        ScenarioGroupIndexes().SelectMany(GroupScenarios).Select(s => s.Name).Order()
            .ShouldBe(Scenarios.Select(s => s.Name).Order());
    }

    [Test]
    [MethodDataSource(nameof(ScenarioGroupIndexes))]
    public void in_process_head_reading_is_the_git_reading(int group)
    {
        var failures = new List<string>();
        foreach (var scenario in GroupScenarios(group))
        {
            try { InProcessReadingIsTheGitReading(scenario); }
            catch (Exception ex) { failures.Add(scenario.Name + ": " + ex); }
        }
        failures.ShouldBeEmpty(string.Join(Environment.NewLine, failures));
    }

    private static IEnumerable<Scenario> GroupScenarios(int group) =>
        Scenarios.Where((_, index) => index % ScenarioGroups == group);

    private static void InProcessReadingIsTheGitReading(Scenario scenario)
    {
        var name = scenario.Name;
        // Executable bits and symlinks: the same early return as LibGit2VsGitWorkingTreeVerdictTests' platform cases
        // (no platform skip to roster; these arguments still run off Windows).
        if (scenario.UnixOnly && OperatingSystem.IsWindows()) return;
        using var repo = new Repo();
        scenario.Arrange(repo);
        var from = scenario.From?.Invoke(repo) ?? repo.Root;

        // In process first: git's own reads here never write the index (GIT_OPTIONAL_LOCKS=0), but keep the order.
        var gitReads = new List<string>();
        var declines = new List<string>();
        var mine = Read(from, inProcess: true, gitReads, declines);
        if (scenario.Decline is { } reason)
        {
            // What was read is git's own reading, so there is nothing to compare it with: a_capture_never_mixes_readers
            // covers the capture of a declined checkout.
            declines.ShouldHaveSingleItem(name).ShouldStartWith(reason, Case.Sensitive, name);
            gitReads.ShouldNotBeEmpty(name + ": declined to git");
        }
        else
        {
            var git = Read(from, inProcess: false, null);
            Facts(mine).ShouldBe(Facts(git), name);
            declines.ShouldBeEmpty(name);
            gitReads.ShouldBeEmpty(name + ": every read in process");
            // The whole capture (two passes) agrees with one reading.
            Facts(SourceSnapshot.CaptureHead(from)).ShouldBe(Facts(git), name + ": capture");
        }
        if (scenario.Code is { } code)
        {
            mine.CaptureStatus.ShouldBe("unknown", name);
            mine.ErrorCode.ShouldBe(code, name);
        }
        if (scenario.Dirty is { } dirty)
        {
            mine.CaptureStatus.ShouldBe("known", name);
            mine.DirtyFiles.ShouldBe(dirty, name);
        }
    }

    [Test]
    public void unborn_head_is_git_exit_both_ways()
    {
        var root = Path.Combine(Path.GetTempPath(), "c835-head-unborn-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            Run(root, "init", "-q");
            var gitReads = new List<string>();
            var declines = new List<string>();
            var mine = Read(root, inProcess: true, gitReads, declines);
            Facts(mine).ShouldBe(Facts(Read(root, inProcess: false, null)));
            mine.ErrorCode.ShouldBe("git_exit");
            declines.ShouldBe(["head"]);
            gitReads.ShouldContain("rev-parse --verify HEAD^{commit}", "HEAD is git's to refuse");
        }
        finally { GitFixtureCleanup.Delete(root); }
    }

    [Test]
    public void linked_worktree_reads_in_process()
    {
        using var repo = new Repo();
        var linked = Path.Combine(Path.GetTempPath(), "c835-head-linked-" + Guid.NewGuid().ToString("N"));
        try
        {
            repo.Git("worktree", "add", "-q", "--detach", linked);
            File.WriteAllText(Path.Combine(linked, "seed.txt"), "linked edit\n");
            var gitReads = new List<string>();
            var mine = Read(linked, inProcess: true, gitReads);
            Facts(mine).ShouldBe(Facts(Read(linked, inProcess: false, null)));
            mine.DirtyFiles.ShouldBe(1);
            gitReads.ShouldBeEmpty();
        }
        finally
        {
            repo.Git("worktree", "remove", "--force", linked);
        }
    }

    // Review round 1: the status compares the work tree with the HEAD of the moment; the commit must be that HEAD.
    // A reset --hard to the parent between the HEAD read and the status (index and work tree now the parent's, so
    // the status is clean) must not certify the newer commit as clean.
    [Test]
    public void head_moved_between_the_commit_and_the_status_declines()
    {
        using var repo = new Repo();
        var parent = repo.Head;
        repo.Write("seed.txt", "second\n");
        repo.Git("commit", "-qam", "second");
        var second = repo.Head;
        var moved = false;
        var declines = new List<string>();
        SourceSnapshot.HeadInProcess.SetReadProbe(stage =>
        {
            if (stage != "head-read" || moved) return;
            moved = true;
            repo.Git("reset", "-q", "--hard", parent);
        });
        SourceObservation mine;
        try { mine = Read(repo.Root, inProcess: true, null, declines); }
        finally { SourceSnapshot.HeadInProcess.SetReadProbe(null); }

        moved.ShouldBeTrue();
        declines.ShouldBe(["head-moved"]);
        (mine.Commit, mine.DirtyFiles).ShouldNotBe((second, (int?)0), "the moved-away commit is never certified clean");
        (mine.Commit, mine.DirtyFiles).ShouldBe((parent, (int?)0), "git reads the checkout as it now is");
    }

    [Test]
    public void index_rewritten_during_the_status_declines()
    {
        using var repo = new Repo();
        var rewritten = false;
        var declines = new List<string>();
        SourceSnapshot.HeadInProcess.SetReadProbe(stage =>
        {
            if (stage != "status-read" || rewritten) return;
            rewritten = true;
            repo.Write("seed.txt", "staged meanwhile\n");
            repo.Git("add", "seed.txt");
        });
        SourceObservation mine;
        try { mine = Read(repo.Root, inProcess: true, null, declines); }
        finally { SourceSnapshot.HeadInProcess.SetReadProbe(null); }

        rewritten.ShouldBeTrue();
        declines.ShouldBe(["index-changed"]);
        mine.DirtyFiles.ShouldBe(1, "git reads the staged change");
    }

    // HEAD, the index and its flags all hold here: only asking for the status again shows the edit.
    [Test]
    public void tracked_file_edited_after_the_status_declines()
    {
        using var repo = new Repo();
        var edited = false;
        var declines = new List<string>();
        SourceSnapshot.HeadInProcess.SetReadProbe(stage =>
        {
            if (stage != "status-read" || edited) return;
            edited = true;
            repo.Write("seed.txt", "edited after it was looked at\n");
        });
        SourceObservation mine;
        try { mine = Read(repo.Root, inProcess: true, null, declines); }
        finally { SourceSnapshot.HeadInProcess.SetReadProbe(null); }

        edited.ShouldBeTrue();
        declines.ShouldBe(["status-moved"]);
        mine.DirtyFiles.ShouldBe(1, "git reads the edit");
    }

    [Test]
    public void switched_off_reads_through_git()
    {
        using var repo = new Repo();
        var declines = new List<string>();
        var gitReads = new List<string>();
        SourceSnapshot.HeadInProcess.SetSwitchedOff(true);
        SourceObservation mine;
        try { mine = Read(repo.Root, inProcess: true, gitReads, declines); }
        finally { SourceSnapshot.HeadInProcess.SetSwitchedOff(false); }
        declines.ShouldBe(["disabled"]);
        gitReads.Count.ShouldBe(5, "toplevel, HEAD, ls-files -v, diff --quiet, status");
        Facts(mine).ShouldBe(Facts(Read(repo.Root, inProcess: false, null)));
    }

    [Test]
    public void a_child_environment_that_moves_the_repository_reads_through_git()
    {
        using var repo = new Repo();
        var declines = new List<string>();
        SourceSnapshot.HeadInProcess.EnvironmentProbe.Value = environment =>
            environment["GIT_OBJECT_DIRECTORY"] = Path.Combine(repo.Root, ".git", "objects");
        try { Read(repo.Root, inProcess: true, null, declines); }
        finally { SourceSnapshot.HeadInProcess.EnvironmentProbe.Value = null; }
        declines.ShouldBe(["environment GIT_OBJECT_DIRECTORY"]);
    }

    // Review round 1: a capture never sets one reader's pass against the other's. The in-process reading stands for both
    // passes; when it declines, both are git's.
    [Test]
    public void a_capture_never_mixes_readers()
    {
        using var repo = new Repo();
        repo.Write("seed.txt", "dirty\n");
        var heads = 0;
        SourceSnapshot.HeadInProcess.SetReadProbe(stage =>
        {
            if (stage == "head-read" && ++heads == 1) throw new InvalidOperationException("the reading declines");
        });
        SourceObservation captured;
        try { captured = SourceSnapshot.CaptureHead(repo.Root); }
        finally { SourceSnapshot.HeadInProcess.SetReadProbe(null); }
        heads.ShouldBe(1, "the in-process reading was attempted once and declined");
        Facts(captured).ShouldBe(Facts(Read(repo.Root, inProcess: false, null)));
        captured.DirtyFiles.ShouldBe(1);
    }

    private static SourceObservation Read(string repository, bool inProcess, ICollection<string>? gitReads,
        ICollection<string>? declines = null)
    {
        try { return SourceSnapshot.ReadHead(repository, inProcess, gitReads, declines); }
        catch (SourceReadException ex) { return SourceObservation.Unknown(ex.Code); }
    }


    private static (string, string?, string?, int?, string?, string?) Facts(SourceObservation o) =>
        (o.CaptureStatus, o.ErrorCode, o.Commit, o.DirtyFiles, o.Fingerprint, o.WorktreeRoot);

    private static string Run(string cwd, params string[] args) => Run(cwd, true, args);

    private static string Run(string cwd, bool check, params string[] args)
    {
        var start = new ProcessStartInfo(CheckpointFixtureProcess.GitExecutable) { WorkingDirectory = cwd };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        var result = CheckpointFixtureProcess.Run(start, 30_000);
        if (check && result.Exit != 0)
            throw new InvalidOperationException("git " + string.Join(' ', args) + " exit " + result.Exit + ": " + result.Stderr);
        return result.Stdout;
    }

    private sealed class Repo : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "c835-head-" + Guid.NewGuid().ToString("N"));

        // Round 9b: every scenario starts from this one seed shape, so it is built once per test process and each
        // repository is a private copy with the template's file times (CheckpointFixtureRepoTemplate): the copied
        // index and its racy entries read as right after the seed commit.
        public Repo() => CheckpointFixtureRepoTemplate.CloneOrBuild("c835-head-seed", Root, Seed);

        private static void Seed(string root)
        {
            Run(root, "init", "-q");
            // The three settings `git config` would write, appended as the same INI text (round 5: three fewer git
            // children per repository; a later `git config core.autocrlf` edits this one key). Round 8a: no
            // background `git maintenance run --auto` child after each fixture commit.
            File.AppendAllText(Path.Combine(root, ".git", "config"),
                "[user]\n\tname = Checkpoint Test\n\temail = checkpoint@example.invalid\n[core]\n\tautocrlf = false\n"
                + "[maintenance]\n\tauto = false\n");
            foreach (var (relative, text) in new[] { (".gitignore", "bin/\nobj/\nbin-*/\n"), ("seed.txt", "seed\n"), ("bin-x/tracked.txt", "tracked\n") })
            {
                var full = Path.Combine(root, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, text);
            }
            // One add: -f matters only for the ignored bin-x/tracked.txt, so this is the two adds' index.
            Run(root, "add", "-f", ".gitignore", "seed.txt", "bin-x/tracked.txt");
            Run(root, "commit", "-qm", "seed");
        }

        public string Head => Git("rev-parse", "HEAD").Trim();

        public string Full(string relative) => Path.Combine(Root, relative);

        public void Write(string relative, string text)
        {
            var full = Full(relative);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }

        public string Git(params string[] args) => Run(Root, args);

        /// <summary>Every tracked file an hour old, then the index rewritten: no entry is racy.</summary>
        public void Settle()
        {
            foreach (var path in Git("ls-files", "-z").Split('\0', StringSplitOptions.RemoveEmptyEntries))
                if (new FileInfo(Full(path)) is { Exists: true, LinkTarget: null } file)
                    file.LastWriteTimeUtc = DateTime.UtcNow.AddHours(-1);
            Git("update-index", "-q", "--refresh");
        }

        /// <summary>A CRLF file committed under core.autocrlf=true with an old mtime (not racy); optionally edited.</summary>
        public void AutoCrlf(bool edit)
        {
            Git("config", "core.autocrlf", "true");
            Write("crlf.txt", "one\r\ntwo\r\n");
            File.SetLastWriteTimeUtc(Full("crlf.txt"), DateTime.UtcNow.AddHours(-1));
            Git("add", "crlf.txt");
            Git("commit", "-qm", "crlf");
            Settle();
            if (edit)
            {
                Write("crlf.txt", "one\r\nTWO\r\n");
                File.SetLastWriteTimeUtc(Full("crlf.txt"), DateTime.UtcNow.AddHours(-1).AddSeconds(5));
            }
        }

        /// <summary>
        /// s.txt committed with an mtime 0.1 s into a past second and the index file's mtime put at 0.5 s into the same
        /// second: git re-reads the entry (same second), libgit2 trusts its stat (earlier). Optionally a same-size edit
        /// with the mtime put back.
        /// </summary>
        public void RacySameSecond(bool edit)
        {
            var second = CommitRacy(("s.txt", "alpha\n"));
            if (!edit) return;
            Write("s.txt", "AAAAA\n");
            File.SetLastWriteTimeUtc(Full("s.txt"), second.AddMilliseconds(100));
        }

        /// <summary>crlf.txt committed racy under core.autocrlf=true; optionally a same-size edit with the mtime put back.</summary>
        public void RacyCrlf(string text = "one\r\ntwo\r\n", string? edit = null)
        {
            Git("config", "core.autocrlf", "true");
            var second = CommitRacy(("crlf.txt", text));
            if (edit is null) return;
            Write("crlf.txt", edit);
            File.SetLastWriteTimeUtc(Full("crlf.txt"), second.AddMilliseconds(100));
        }

        /// <summary>id.txt under the ident attribute, committed holding <c>$Id$</c>.</summary>
        public void Ident() => CommitRacy((".gitattributes", "id.txt ident\n"), ("id.txt", "$Id$\n"));

        /// <summary>
        /// Commits <paramref name="files"/> with mtimes 0.1 s into a past second, then puts the index file's mtime 0.5 s
        /// into the same second, so those entries are racy to git (same second) and trusted by libgit2 (earlier), not by
        /// the luck of the clock. Returns that second.
        /// </summary>
        public DateTime CommitRacy(params (string Path, string Text)[] files)
        {
            var second = DateTime.UtcNow.AddMinutes(-10);
            second = second.AddTicks(-(second.Ticks % TimeSpan.TicksPerSecond));
            foreach (var (path, text) in files)
            {
                Write(path, text);
                File.SetLastWriteTimeUtc(Full(path), second.AddMilliseconds(100));
            }
            Git(["add", .. files.Select(file => file.Path)]);
            Git("commit", "-qm", "racy");
            File.SetLastWriteTimeUtc(Path.Combine(Root, ".git", "index"), second.AddMilliseconds(500));
            return second;
        }

        /// <summary>A committed .gitattributes holding <paramref name="text"/>.</summary>
        public void CommitAttributes(string text)
        {
            Write(".gitattributes", text);
            Git("add", ".gitattributes");
            Git("commit", "-qm", "attributes");
        }

        /// <summary>A content conflict on seed.txt from a merge.</summary>
        public void Conflict()
        {
            Git("checkout", "-q", "-b", "other");
            Write("seed.txt", "other\n");
            Git("commit", "-qam", "other");
            Git("checkout", "-q", "-");
            Write("seed.txt", "mine\n");
            Git("commit", "-qam", "mine");
            Run(Root, false, "merge", "-q", "other");
        }

        public void Dispose() => GitFixtureCleanup.Delete(Root);
    }
}
