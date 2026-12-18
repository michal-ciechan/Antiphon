using System.Text;
using Antiphon.Checkpoints;
using Antiphon.HostCleanup.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

// Group-110 round 14 (the git seam): checkpoint logic tests answer git from InMemoryCheckpointGit, so only these
// contracts run the real adapter (CheckpointGitAdapter: libgit2 first, hardened git otherwise). Each scenario drives a
// real repository (isolated git config) and the fake over the same work tree in lockstep, then asks both every
// ICheckpointGit question and requires the same answer, the fake's commit pinned to the real id. Every scenario runs on
// both of the adapter's routes (Route): libgit2 in process and the hardened git child, so git's own output parsers
// (porcelain v2 status, ls-files -z -s / --others) and the direct git.exe launch are held to the fake as well. They run when the
// adapter, the seam or the fake changes; a drift here means the fake no longer stands in for git.
// Git lane: git children on repositories the class owns, no build and no tool process.
[Category("Unit")]
[ParallelLimiter<CheckpointGitSpawnLimit>]
public sealed class CheckpointGitFidelityTests : CheckpointTestBase
{
    private const string Ignore = "bin-*/\nobj/\n*.dat\n.antiphon/\nnode_modules/\n";

    [Test]
    [Arguments(Route.LibGit2)]
    [Arguments(Route.GitChild)]
    public void clean_checkout_answers_alike(Route route)
    {
        using var twin = Twin.Create(TempDir(), route);
        twin.Write(".gitignore", Ignore);
        twin.Write("App/App.csproj", "<Project />\n");
        twin.Write("App/Marker.cs", "namespace App;\n");
        twin.Write("sub/.gitignore", "/local.txt\n*.tmp\n");
        twin.Write("sub/deeper/local.txt", "not anchored there, so tracked\n");
        twin.AddAll();
        twin.Commit();
        twin.Write("notes.txt", "untracked\n");
        twin.Write("sub/new.cs", "untracked in a folder\n");
        twin.Write("sub/local.txt", "anchored ignore\n");
        twin.Write("sub/deeper/scratch.tmp", "nested rule, any depth below it\n");
        twin.Write("scratch.tmp", "the nested rule does not reach the root\n");
        twin.Write("App/obj/stale.txt", "ignored directory\n");
        twin.Write("App/bin-a/App.dll", "ignored glob directory\n");
        twin.Write("data.dat", "ignored glob\n");
        twin.Write("node_modules/pkg/index.js", "ignored tree\n");
        twin.Write(".antiphon/evidence.json", "{}\n");

        twin.AssertSame(committed: "App/Marker.cs");
    }

    [Test]
    [Arguments(Route.LibGit2)]
    [Arguments(Route.GitChild)]
    public void dirty_checkout_answers_alike(Route route)
    {
        using var twin = Twin.Create(TempDir(), route);
        twin.Write(".gitignore", Ignore);
        twin.Write("App/App.csproj", "<Project />\n");
        twin.Write("App/Marker.cs", "namespace App;\n");
        twin.Write("App/Gone.cs", "deleted later\n");
        twin.Write("App/Staged.cs", "staged then reverted\n");
        twin.Write("App/Uncached.cs", "removed from the index only\n");
        twin.Write("App/obj/forced.txt", "force-added under an ignored folder\n");
        twin.AddAll();
        twin.Add("App/obj/forced.txt", force: true);
        twin.Commit();

        twin.Write("App/Marker.cs", "namespace App; // edited\n");
        File.Delete(Path.Combine(twin.Root, "App", "Gone.cs"));
        twin.Write("App/New.cs", "staged new file\n");
        twin.Add("App/New.cs");
        twin.Write("App/Staged.cs", "staged edit\n");
        twin.Add("App/Staged.cs");
        twin.Write("App/Staged.cs", "staged then reverted\n");
        twin.RemoveCached("App/Uncached.cs");
        twin.Write("App/obj/forced.txt", "edited tracked file under an ignored folder\n");
        twin.Write("App/obj/stale.txt", "ignored\n");

        twin.AssertSame(committed: "App/Gone.cs");
    }

    [Test]
    [Arguments("assume-unchanged", Route.LibGit2)]
    [Arguments("assume-unchanged", Route.GitChild)]
    [Arguments("skip-worktree", Route.LibGit2)]
    [Arguments("skip-worktree", Route.GitChild)]
    public void hidden_index_flag_answers_alike(string flag, Route route)
    {
        using var twin = Twin.Create(TempDir(), route);
        twin.Write(".gitignore", Ignore);
        twin.Write("App/Marker.cs", "namespace App;\n");
        twin.Write("App/Other.cs", "other\n");
        twin.AddAll();
        twin.Commit();
        twin.SetFlag("App/Marker.cs", flag);
        twin.Write("App/Marker.cs", "namespace App; // hidden edit\n");

        twin.AssertSame(committed: "App/Other.cs");
    }

    [Test]
    [Arguments(Route.LibGit2)]
    [Arguments(Route.GitChild)]
    public void detached_head_answers_alike(Route route)
    {
        using var twin = Twin.Create(TempDir(), route);
        twin.Write(".gitignore", Ignore);
        twin.Write("App/Marker.cs", "namespace App;\n");
        twin.AddAll();
        twin.Commit();
        twin.Write("App/Marker.cs", "namespace App; // second\n");
        twin.AddAll();
        twin.Commit();
        twin.Detach();

        twin.AssertSame(committed: "App/Marker.cs");
    }

    [Test]
    [Arguments(Route.LibGit2)]
    [Arguments(Route.GitChild)]
    public void unborn_head_answers_alike(Route route)
    {
        using var twin = Twin.Create(TempDir(), route);
        twin.Write(".gitignore", Ignore);
        twin.Write("App/Marker.cs", "namespace App;\n");
        twin.AddAll();

        twin.AssertSame(committed: null);
    }

    [Test]
    [Arguments(Route.LibGit2)]
    [Arguments(Route.GitChild)]
    public void directory_outside_any_repository_answers_alike(Route route)
    {
        var outside = Path.Combine(TempDir(), "plain");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "file.txt"), "no repository here\n");
        var fake = new InMemoryCheckpointGit(Path.Combine(TempDir(), "elsewhere"));

        var expected = Answers(fake, outside, null);
        // The one answer that depends on the route (pre-existing, both refusals): outside any repository the git reading's
        // rev-parse exits 128 (git_exit) where libgit2 finds no root (root_invalid). The fake answers as libgit2 does.
        if (route == Route.GitChild)
            expected = expected.Replace("ReadSource: throws root_invalid\n", "ReadSource: throws git_exit\n", StringComparison.Ordinal);
        Real(route, outside, null).ShouldBe(expected);

        // Group-110 round 40: the head capture a run records for such a folder (CheckpointImportTests' run test now
        // passes this observation in instead of capturing it): unknown, git_exit, on either route.
        SourceObservation captured;
        if (route == Route.LibGit2) captured = SourceSnapshot.CaptureHead(outside);
        else
        {
            using var gitChild = ToolLibGit2.ForceGitChild();
            captured = SourceSnapshot.CaptureHead(outside);
        }
        captured.CaptureStatus.ShouldBe("unknown");
        captured.ErrorCode.ShouldBe("git_exit");
    }

    // Custody's tracked-path question (group-110 round 36): the fake (InMemoryCheckpointGit as ICheckpointTrackedPaths)
    // and the real answerer (CheckpointTrackedIndex) over the same checkout give the same answer for every probe, so the
    // custody logic tests that answer from the fake decide as the real cache would.
    [Test]
    public void tracked_path_answers_alike()
    {
        using var twin = Twin.Create(TempDir(), Route.LibGit2);
        foreach (var file in new[] { "a.txt", "dir/b.txt", "dir/sub/c.txt", "dir.txt", "Mixed/Case.txt", "unicodé/É.txt", "untracked/x.txt" })
            twin.Write(file, file + "\n");
        foreach (var file in new[] { "a.txt", "dir/b.txt", "dir/sub/c.txt", "dir.txt", "Mixed/Case.txt", "unicodé/É.txt" })
            twin.Add(file);
        twin.Commit();
        var probes = new[]
        {
            "", "a.txt", "dir", "dir/sub", "dir/sub/c.txt", "dir.txt", "di", "dirx", "untracked", "untracked/x.txt",
            "nope/deeper", "DIR", "mixed/case.txt", "MIXED", "A.TXT", "unicodé", "UNICODé", "unicodé/é.txt",
        };
        var compared = 0;
        foreach (var probe in probes)
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(twin.Root, probe.Replace('/', Path.DirectorySeparatorChar))));
            var real = CheckpointTrackedIndex.Instance.Tracked(twin.Root, [full]);
            real.Refusal.ShouldBeNull(probe);
            twin.Fake.Tracked(twin.Root, [full]).ShouldBe(real, "fake vs real for '" + probe + "'");
            compared++;
        }
        // Several paths at once: tracked when any one is.
        var many = new[] { "dirx", "nope", "dir/sub" }.Select(p => Path.Combine(twin.Root, p.Replace('/', Path.DirectorySeparatorChar))).ToArray();
        twin.Fake.Tracked(twin.Root, many).ShouldBe(CheckpointTrackedIndex.Instance.Tracked(twin.Root, many));
        // Each refuses a path outside the checkout; the fake also refuses any checkout it does not model.
        var outside = Path.GetDirectoryName(twin.Root)!;
        twin.Fake.Tracked(twin.Root, [outside]).ShouldBe(CheckpointTrackedIndex.Instance.Tracked(twin.Root, [outside]));
        twin.Fake.Tracked(outside, [Path.Combine(outside, "x")]).Refusal.ShouldBe("tracked-index-refused: unmodelled-checkout");
        compared.ShouldBe(probes.Length);
    }

    /// <summary>
    /// The real adapter's two routes: libgit2 in process (what a test host and the tool use where it loads), and the
    /// hardened git child (a host without libgit2, and every read libgit2 declines), which parses git's porcelain and
    /// ls-files output and starts git through the shared GitExecutable resolver.
    /// </summary>
    public enum Route { LibGit2, GitChild }

    // The real adapter's answers on one route. On the git-child route libgit2 must really be off for the flow.
    private static string Real(Route route, string root, string? committed)
    {
        if (route == Route.LibGit2) return Answers(CheckpointGitAdapter.Instance, root, committed);
        using var gitChild = ToolLibGit2.ForceGitChild();
        ToolLibGit2.Available.ShouldBeFalse("the git-child route must not read through libgit2");
        return Answers(CheckpointGitAdapter.Instance, root, committed);
    }

    // Every ICheckpointGit answer for the checkout at root, one line each, so a mismatch names the question.
    private static string Answers(ICheckpointGit git, string root, string? committed)
    {
        var text = new StringBuilder();
        using var batch = git.ReadBatch();
        var top = git.TopLevel(root);
        Line(text, "TopLevel", Render(top, value => value));
        Line(text, "TopLevel(subfolder)", Render(git.TopLevel(Path.Combine(root, "App")), value => value));
        Line(text, "TopLevel(missing folder)", Render(git.TopLevel(Path.Combine(root, "no-such-folder")), value => value));
        var repository = top.Value ?? root;
        var head = git.Head(repository);
        Line(text, "Head", Render(head, value => value));
        Line(text, "IndexEntries", Render(git.IndexEntries(repository),
            value => string.Join(" | ", value.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key + "=" + pair.Value))));
        Line(text, "OtherPaths", Render(git.OtherPaths(repository, ignored: false), Sorted));
        Line(text, "OtherPaths(ignored)", Render(git.OtherPaths(repository, ignored: true), Sorted));
        Line(text, "DirtyTrackedPaths", Render(git.DirtyTrackedPaths(repository), value => string.Join(" | ", value)));
        Line(text, "ReadSource", Outcome(() =>
        {
            var read = git.ReadSource(root);
            return Path.GetFullPath(read.Root) + " " + read.Commit + " " + string.Join(" | ", read.Entries
                .OrderBy(entry => entry.Path, StringComparer.Ordinal).ThenBy(entry => entry.HeadMode is null && entry.IndexMode is null)
                .Select(entry => $"{entry.Path}:{entry.HeadMode}:{entry.HeadOid}:{entry.IndexMode}:{entry.IndexOid}"));
        }));
        Line(text, "ReadHeadTwice", Outcome(() =>
        {
            var (first, second) = git.ReadHeadTwice(root);
            return Head(first) + " / " + Head(second);
        }));
        Line(text, "DescribeHead", git.DescribeHead(root));
        Line(text, "DescribeBranch", git.DescribeBranch(root));
        var snapshot = git.DiagnosticSnapshot(root, trackedOnly: true).ReplaceLineEndings("\n").Split('\n');
        Line(text, "DiagnosticSnapshot", string.Join(" | ", snapshot.Take(2)));
        if (head.Value is { } commit && committed is not null)
        {
            Line(text, "ReadCommittedFile", Outcome(() => Encoding.UTF8.GetString(git.ReadCommittedFile(repository, commit, committed))));
            Line(text, "ReadCommittedFile(missing)", Outcome(() => Encoding.UTF8.GetString(git.ReadCommittedFile(repository, commit, "no/such/file"))));
        }
        return text.ToString();

        static string Head(HeadReading reading) =>
            $"{reading.Root} {reading.Commit} error={reading.IndexError} dirty={Math.Max(reading.DiffExit, reading.TrackedStatus.Count(b => b == 0))} "
            + Encoding.UTF8.GetString(reading.TrackedStatus).Replace('\0', '|');
    }

    private static void Line(StringBuilder text, string question, string answer) =>
        text.Append(question).Append(": ").Append(answer.Replace("\r", "\\r").Replace("\n", "\\n")).Append('\n');

    private static string Sorted(IReadOnlyList<string> paths) => string.Join(" | ", paths.Order(StringComparer.Ordinal));

    private static string Render<T>(GitAnswer<T> answer, Func<T, string> render) where T : class =>
        answer.Error is { } error ? "refused " + error : render(answer.Value!);

    private static string Outcome(Func<string> read)
    {
        try { return read(); }
        catch (SourceReadException ex) { return "throws " + ex.Code; }
        catch (IOException ex) { return "throws IOException " + ex.Message; }
    }

    /// <summary>A real repository (isolated git) and the fake over the same work tree, driven in lockstep.</summary>
    private sealed class Twin : IDisposable
    {
        private readonly CheckpointFixtureGitEnvironment _git;

        private readonly Route _route;

        private Twin(string root, CheckpointFixtureGitEnvironment git, Route route)
        {
            Root = root;
            _git = git;
            _route = route;
            Fake = new InMemoryCheckpointGit(root, "fixture");
        }

        public string Root { get; }

        public InMemoryCheckpointGit Fake { get; }

        public static Twin Create(string scope, Route route)
        {
            var root = Path.Combine(scope, "repo");
            Directory.CreateDirectory(root);
            var git = CheckpointFixtureGitEnvironment.Create(Path.Combine(scope, "git-isolation"));
            git.Git(root, "init", "-b", "fixture");
            // The adapter's git child runs in this test host's environment and, with global config off, still reads the
            // user's default ignore file (~/.config/git/ignore), which the fake does not model. An empty excludes file in
            // the repository's own config replaces it for git and libgit2 alike, so the answers do not depend on the host.
            var excludes = Path.Combine(scope, "no-user-ignore");
            File.WriteAllText(excludes, "");
            git.Git(root, "config", "core.excludesFile", excludes.Replace('\\', '/'));
            return new Twin(root, git, route);
        }

        public void Write(string relative, string content)
        {
            var path = Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        public void AddAll()
        {
            _git.Git(Root, "add", "-A");
            Fake.AddAll();
        }

        public void Add(string relative, bool force = false)
        {
            _git.Git(Root, force ? ["add", "-f", "--", relative] : ["add", "--", relative]);
            Fake.Add(relative, force);
        }

        public void RemoveCached(string relative)
        {
            _git.Git(Root, "rm", "--cached", "-q", "--", relative);
            Fake.RemoveCached(relative);
        }

        public void SetFlag(string relative, string flag)
        {
            _git.Git(Root, "update-index", "--" + flag, "--", relative);
            if (flag == "assume-unchanged") Fake.SetAssumeUnchanged(relative);
            else Fake.SetSkipWorktree(relative);
        }

        public void Commit()
        {
            _git.Git(Root, "-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid", "-c", "commit.gpgsign=false",
                "commit", "-qm", "fixture", "--no-verify");
            Fake.Commit(_git.Git(Root, "rev-parse", "HEAD").Trim());
        }

        public void Detach()
        {
            _git.Git(Root, "checkout", "-q", "--detach");
            Fake.Detach();
        }

        public void AssertSame(string? committed)
        {
            var real = Real(_route, Root, committed);
            var fake = Answers(Fake, Root, committed);
            fake.ShouldBe(real, "the in-memory fake must answer as the real adapter does");
        }

        public void Dispose() => _git.Dispose();
    }
}
