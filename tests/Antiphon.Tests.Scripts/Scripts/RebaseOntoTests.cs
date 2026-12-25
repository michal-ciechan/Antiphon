using Antiphon.Nightly;
using Antiphon.Tests.Scripts.Nightly;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// antiphon-scripts rebase-onto (Antiphon.Nightly.RebaseOnto, 2026-12-17) with real git in a temporary repository and a fake
/// index driver: the launcher answers the driver build, and each driver run writes tests/derived-impact-index.json as the
/// sorted list of the repository's *.txt files, so the "right" index of any tree is known. A stop on the index alone is
/// regenerated and the rebase goes on; a stop on another file is handed back and --continue finishes it (also when the
/// caller staged the index with its conflict markers); an index that merged cleanly as text but not as an index is left
/// changed; a malformed line is a usage error. Git is the only child process.
/// </summary>
[Category("Integration")]
[ParallelLimiter<GitProcessSpawnLimit>]
public sealed class RebaseOntoTests
{
    private const string Index = "tests/derived-impact-index.json";

    [Test, Timeout(120_000)]
    public void A_stop_on_the_index_alone_is_regenerated_and_the_rebase_finishes(CancellationToken token)
    {
        using var world = new World("rebase-onto-index");
        world.Commit("master", "master adds m", ("m.txt", "m"));
        world.Branch("feature", "base");
        world.Commit("feature", "feature adds b", ("b.txt", "b"));
        world.Commit("feature", "feature adds c", ("c.txt", "c"));

        var run = world.Rebase("master");

        run.Exit.ShouldBe(0, run.Error);
        world.InProgress().ShouldBeFalse();
        world.Git("show", "HEAD:" + Index).ShouldBe("a.txt\nb.txt\nc.txt\nm.txt\n");
        world.Git("show", "HEAD~1:" + Index).ShouldBe("a.txt\nb.txt\nm.txt\n", "each replayed commit gets its own regenerated index");
        world.Git("rev-parse", "HEAD~2").ShouldBe(world.Git("rev-parse", "master"));
        world.Git("log", "--format=%s", "master..HEAD").ShouldBe("feature adds c\nfeature adds b\n");
        world.Git("status", "--porcelain").ShouldBeEmpty();
        run.Out.ShouldContain("done; " + Index + " is current (2 conflicts regenerated)");
        world.Launches().ShouldBe(["build", "run", "run", "run"], "one driver build, one run per stop and one final run");
    }

    [Test, Timeout(120_000)]
    public void A_stop_on_another_file_is_handed_back_and_continue_regenerates_the_staged_index(CancellationToken token)
    {
        using var world = new World("rebase-onto-other");
        world.Commit("master", "master edits a", ("a.txt", "master"), ("m.txt", "m"));
        world.Branch("feature", "base");
        world.Commit("feature", "feature edits a", ("a.txt", "feature"), ("b.txt", "b"));

        var stopped = world.Rebase("master");

        stopped.Exit.ShouldBe(1);
        world.InProgress().ShouldBeTrue("the rebase stays where git left it");
        stopped.Error.ShouldContain("on conflicts it does not resolve: a.txt");
        stopped.Error.ShouldContain("(leave " + Index + ": --continue regenerates it), then run: antiphon rebase-onto --continue");
        world.Launches().ShouldBeEmpty("nothing is regenerated over a tree with other conflicts");

        world.Write(("a.txt", "both"));
        world.Git("add", "-A");
        RebaseOnto.HasConflictMarkers(world.Read(Index)).ShouldBeTrue("the caller staged the index with its markers");

        var resumed = world.Rebase(null);

        resumed.Exit.ShouldBe(0, resumed.Error);
        world.InProgress().ShouldBeFalse();
        world.Git("show", "HEAD:" + Index).ShouldBe("a.txt\nb.txt\nm.txt\n");
        world.Git("show", "HEAD:a.txt").ShouldBe("both\n");
        world.Git("log", "-1", "--format=%s").ShouldBe("feature edits a\n", "the replayed commit keeps its message: no editor");
        world.Git("status", "--porcelain").ShouldBeEmpty();
    }

    [Test, Timeout(120_000)]
    public void An_index_that_merged_cleanly_but_is_stale_is_left_changed(CancellationToken token)
    {
        using var world = new World("rebase-onto-stale");
        world.Commit("master", "master adds m", ("m.txt", "m"));
        world.Branch("feature", "base");
        world.Commit("feature", "feature adds b without its index", regenerate: false, ("b.txt", "b"));

        var run = world.Rebase("master");

        run.Exit.ShouldBe(1);
        world.InProgress().ShouldBeFalse("the rebase itself finished");
        run.Error.ShouldContain("differs from the committed one");
        world.Git("status", "--porcelain").ShouldBe(" M " + Index + "\n");
        world.Read(Index).ShouldBe("a.txt\nb.txt\nm.txt\n");
        world.Launches().ShouldBe(["build", "run"]);
    }

    [Test, Timeout(120_000)]
    public void Continue_without_a_rebase_and_a_second_rebase_are_refused(CancellationToken token)
    {
        using var world = new World("rebase-onto-refused");
        world.Commit("master", "master edits a", ("a.txt", "master"));
        world.Branch("feature", "base");
        world.Commit("feature", "feature edits a", ("a.txt", "feature"));

        var idle = world.Rebase(null);
        idle.Exit.ShouldBe(1);
        idle.Error.ShouldContain("no rebase is in progress");

        world.Rebase("master").Exit.ShouldBe(1);
        world.InProgress().ShouldBeTrue();
        var again = world.Rebase("master");
        again.Exit.ShouldBe(1);
        again.Error.ShouldContain("a rebase is already in progress");
        world.Launches().ShouldBeEmpty();
    }

    [Test]
    [Arguments("")]
    [Arguments("master --continue")]
    [Arguments("--no-build")]
    [Arguments("master extra")]
    [Arguments("master --repo")]
    [Arguments("-master")]
    public void A_malformed_line_is_a_usage_error(string line)
    {
        var arguments = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Should.Throw<NightlyUsageException>(() => RebaseOntoOptions.Parse(arguments, Root("checkout"), Root("elsewhere"), null));
    }

    [Test]
    public void The_upstream_or_continue_and_the_flags_are_read()
    {
        var options = RebaseOntoOptions.Parse(["origin/master", "--no-build", "--repo", "land"], Root("checkout"), Root("elsewhere"), "4");
        (options.Upstream, options.Continue, options.NoBuild, options.Repo, options.MaxCpuCount)
            .ShouldBe(("origin/master", false, true, Path.Combine(Root("elsewhere"), "land"), "4"));
        var resumed = RebaseOntoOptions.Parse(["--continue"], Root("checkout"), Root("elsewhere"), null);
        (resumed.Upstream, resumed.Continue, resumed.Repo).ShouldBe(("", true, Root("checkout")));
        RebaseOnto.HasConflictMarkers("x\n<<<<<<< HEAD\ny\n").ShouldBeTrue();
        RebaseOnto.HasConflictMarkers("<<<<<<<< not a marker\n").ShouldBeFalse();
    }

    private static string Root(string name) => OperatingSystem.IsWindows() ? @"C:\fixture\" + name : "/fixture/" + name;

    /// <summary>A repository on master with a.txt and its index ("base"), and a checkout holding the fake driver project.</summary>
    private sealed class World : IDisposable
    {
        private readonly NightlyFixture _fixture;
        private readonly RecordingLauncher _launcher;
        private readonly string _checkout;

        public World(string prefix)
        {
            _fixture = NightlyFixture.Create(prefix);
            Repo = _fixture.PathOf("repo");
            _checkout = _fixture.PathOf("checkout");
            var project = ImpactIndexRegeneration.ProjectPath(_checkout);
            Directory.CreateDirectory(Path.GetDirectoryName(project)!);
            File.WriteAllText(project, "<Project Sdk=\"Microsoft.NET.Sdk\" />\n");
            Directory.CreateDirectory(Repo);
            Git("init", "-q", "-b", "master");
            foreach (var (key, value) in new[] { ("user.name", "rebase"), ("user.email", "rebase@example.invalid"), ("commit.gpgsign", "false"), ("core.autocrlf", "false") })
                Git("config", key, value);
            Commit("master", "base", ("a.txt", "a"));
            Git("branch", "base");
            _launcher = new RecordingLauncher(launch =>
            {
                if (launch.Arguments[0] == "run") File.WriteAllText(Path.Combine(launch.Arguments[^1], "tests", "derived-impact-index.json"), Expected(launch.Arguments[^1]));
                return new NightlyLaunchResult { ExitCode = 0 };
            });
        }

        public string Repo { get; }

        public void Branch(string name, string from) => Git("checkout", "-q", "-b", name, from);

        public void Commit(string branch, string message, params (string Path, string Text)[] changes) => Commit(branch, message, true, changes);

        public void Commit(string branch, string message, bool regenerate, params (string Path, string Text)[] changes)
        {
            if (Git("branch", "--show-current").Trim() != branch) Git("checkout", "-q", branch);
            Write(changes);
            if (regenerate) Write((Index, Expected(Repo)));
            Git("add", "-A");
            Git("commit", "-q", "-m", message);
        }

        public void Write(params (string Path, string Text)[] changes)
        {
            foreach (var (path, text) in changes)
            {
                var full = Path.Combine(Repo, path);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, text);
            }
        }

        public string Read(string path) => File.ReadAllText(Path.Combine(Repo, path));

        public (int Exit, string Out, string Error) Rebase(string? upstream)
        {
            _fixture.Out.GetStringBuilder().Clear();
            _fixture.Error.GetStringBuilder().Clear();
            string[] arguments = upstream == null ? ["--continue", "--repo", Repo] : [upstream, "--repo", Repo];
            var host = NightlyHost.Create(TimeProvider.System, _launcher, _fixture.Out, _fixture.Error, TextWriter.Null, NightlyNativeGit.Run, null, null);
            var exit = RebaseOnto.Run(RebaseOntoOptions.Parse(arguments, _checkout, _fixture.Root, null), host, new System.IO.Abstractions.FileSystem());
            return (exit, _fixture.Out.ToString(), _fixture.Error.ToString());
        }

        public IReadOnlyList<string> Launches() => _launcher.Launches.Select(launch => launch.Arguments[0]).ToArray();

        public bool InProgress() =>
            Directory.Exists(Path.Combine(Repo, ".git", "rebase-merge")) || Directory.Exists(Path.Combine(Repo, ".git", "rebase-apply"));

        public string Git(params string[] arguments)
        {
            var result = NightlyNativeGit.Run(Repo, arguments);
            result.ExitCode.ShouldBe(0, "git " + string.Join(" ", arguments) + ": " + result.Output);
            return result.Output.Replace("\r\n", "\n");
        }

        public void Dispose() => _fixture.Dispose();

        private static string Expected(string repo) =>
            string.Concat(Directory.GetFiles(repo, "*.txt").Select(Path.GetFileName).Order(StringComparer.Ordinal).Select(name => name + "\n"));
    }
}
