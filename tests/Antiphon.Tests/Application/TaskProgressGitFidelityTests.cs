using System.Text;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

// Group-110 round 15 (the shared in-memory git model): FakeTaskProgressGit is a thin adapter over
// InMemoryGitRepository, and the completion-progress policy tests answer every commit/ref graph question from it. These
// contracts build a real repository (merge, side branch, orphan root, linked and detached worktrees, fixed committer
// times), give the fake the same world in model terms (the real ids, the parents, the times, the refs, each
// worktree's HEAD), then ask the real TaskProgressGit and the fake the same questions and require the same answers.
// Covered: RevParseCommitAsync (HEAD, full refs, full ids, ^{commit}, absent names), IsAncestorAsync over every pair,
// HasObjectAsync, CommitTimeAsync, SymbolicHeadAsync and CommonDirectoryAsync per worktree. Not covered, on purpose:
// the remote, fetch, pin and run answers (policy fakes with their own hooks), short ref names and abbreviated or
// upper-case ids (the fake takes full names and ids only), and blob/tree presence (a graph-only world has none).
// A drift here means the model no longer stands in for git for those questions.
[Category("Integration")]
[ParallelLimiter<GitProcessSpawnLimit>]
public sealed class TaskProgressGitFidelityTests
{
    private const string Absent = "0123456789abcdef0123456789abcdef01234567";
    private static readonly DateTime Epoch = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task commit_graph_answers_alike()
    {
        using var repo = new ScratchGitRepo("g110-progress-graph");
        var world = await World.BuildAsync(repo);

        var questions = new Questions(repo.Path, world.Commits);
        var real = await questions.AskAsync(new TaskProgressGit(), [repo.Path]);
        var fake = await questions.AskAsync(world.Fake, [repo.Path]);

        fake.ShouldBe(real, "the in-memory model must answer the graph questions as real git does");
    }

    [Test]
    public async Task worktree_heads_answer_alike()
    {
        using var repo = new ScratchGitRepo("g110-progress-worktrees");
        var world = await World.BuildAsync(repo);
        var linked = Path.Combine(repo.WorktreeRoot, "feature");
        var detached = Path.Combine(repo.WorktreeRoot, "detached");
        await repo.GitAsync("worktree", "add", "-q", "-b", "feature", linked, world.B);
        await repo.GitAsync("worktree", "add", "-q", "--detach", detached, world.A);
        world.Fake.LocalRefs["refs/heads/feature"] = world.B;
        world.Fake.Repository.Attach(linked, "feature");
        world.Fake.HeadsByPath[detached] = world.A;
        world.Fake.Repository.Detach(detached);

        var questions = new Questions(repo.Path, world.Commits);
        var real = await questions.AskAsync(new TaskProgressGit(), [repo.Path, linked, detached], graph: false);
        var fake = await questions.AskAsync(world.Fake, [repo.Path, linked, detached], graph: false);

        fake.ShouldBe(real, "each worktree's HEAD, symbolic ref and common directory must answer as real git does");
    }

    [Test]
    public async Task detached_main_checkout_answers_alike()
    {
        using var repo = new ScratchGitRepo("g110-progress-detached");
        var world = await World.BuildAsync(repo);
        await repo.GitAsync("checkout", "-q", "--detach", world.C);
        world.Fake.LocalRefs[InMemoryGitRepository.Head] = world.C;
        world.Fake.Repository.Detach(repo.Path);

        var questions = new Questions(repo.Path, world.Commits);
        var real = await questions.AskAsync(new TaskProgressGit(), [repo.Path], graph: false);
        var fake = await questions.AskAsync(world.Fake, [repo.Path], graph: false);

        fake.ShouldBe(real, "a detached checkout must answer as real git does");
    }

    /// <summary>
    /// The real repository and the fake's model of it: A, then B on master and C on side, merged as M (master), and an
    /// unrelated orphan root U (lone), each with a fixed committer time an hour apart. HEAD is master, attached.
    /// </summary>
    private sealed record World(FakeTaskProgressGit Fake, string A, string B, string C, string M, string U)
    {
        public IReadOnlyList<(string Name, string Id)> Commits => [("A", A), ("B", B), ("C", C), ("M", M), ("U", U)];

        public static async Task<World> BuildAsync(ScratchGitRepo repo)
        {
            var a = await CommitAsync(repo, "a.txt", 0);
            var b = await CommitAsync(repo, "b.txt", 1);
            await repo.GitAsync("checkout", "-q", "-b", "side", a);
            var c = await CommitAsync(repo, "c.txt", 2);
            await repo.GitAsync("checkout", "-q", "master");
            await GitAtAsync(repo, 3, "merge", "-q", "--no-ff", "-m", "merge side", "side");
            var m = (await repo.GitReadAsync("rev-parse", "HEAD")).Trim();
            await repo.GitAsync("checkout", "-q", "--orphan", "lone");
            var u = await CommitAsync(repo, "u.txt", 4);
            await repo.GitAsync("checkout", "-q", "-f", "master");

            var fake = new FakeTaskProgressGit();
            var model = fake.Repository;
            model.AddCommit(a);
            model.AddCommit(b, a);
            model.AddCommit(c, a);
            model.AddCommit(m, b, c);
            model.AddCommit(u);
            foreach (var (id, hour) in new[] { (a, 0), (b, 1), (c, 2), (m, 3), (u, 4) })
                model.CommitTimes[id] = Epoch.AddHours(hour);
            model.LocalRefs["refs/heads/master"] = m;
            model.LocalRefs["refs/heads/side"] = c;
            model.LocalRefs["refs/heads/lone"] = u;
            model.LocalRefs[InMemoryGitRepository.Head] = m;
            model.SymbolicHeads[repo.Path] = "refs/heads/master";
            // The common directory is configured data in the model; the contract is that every worktree reports it.
            model.CommonDirectory = await new TaskProgressGit().CanonicalDirectoryAsync(Path.Combine(repo.Path, ".git"), default);
            return new World(fake, a, b, c, m, u);
        }

        private static async Task<string> CommitAsync(ScratchGitRepo repo, string file, int hour)
        {
            await File.WriteAllTextAsync(Path.Combine(repo.Path, file), file + "\n");
            await repo.GitAsync("add", "--", file);
            await GitAtAsync(repo, hour, "commit", "-q", "--no-verify", "-m", file);
            return (await repo.GitReadAsync("rev-parse", "HEAD")).Trim();
        }

        private static async Task GitAtAsync(ScratchGitRepo repo, int hour, params string[] args)
        {
            var stamp = "@" + new DateTimeOffset(Epoch.AddHours(hour)).ToUnixTimeSeconds() + " +0000";
            var env = new Dictionary<string, string> { ["GIT_AUTHOR_DATE"] = stamp, ["GIT_COMMITTER_DATE"] = stamp };
            var result = await ScratchGitRepo.GitInAsync(repo.Path, env, ["-c", "commit.gpgsign=false", .. args]);
            result.Ok.ShouldBeTrue($"git {string.Join(' ', args)} must succeed: {result.StdErr}");
        }
    }

    /// <summary>Every graph question, one line each, so a mismatch names the question (ids are named, not printed).</summary>
    private sealed class Questions(string main, IReadOnlyList<(string Name, string Id)> commits)
    {
        public async Task<string> AskAsync(ITaskProgressGit git, IReadOnlyList<string> worktrees, bool graph = true)
        {
            var text = new StringBuilder();
            foreach (var worktree in worktrees)
            {
                var at = worktree == main ? "main" : Path.GetFileName(worktree);
                Line(text, $"[{at}] RevParse(HEAD)", Show(await git.RevParseCommitAsync(worktree, "HEAD", default)));
                Line(text, $"[{at}] RevParse(HEAD^{{commit}})", Show(await git.RevParseCommitAsync(worktree, "HEAD^{commit}", default)));
                var symbolic = await git.SymbolicHeadAsync(worktree, default);
                Line(text, $"[{at}] SymbolicHead", $"{symbolic.Succeeded} {symbolic.FullRef} {symbolic.Reason}");
                Line(text, $"[{at}] CommonDirectory", await git.CommonDirectoryAsync(worktree, default));
            }
            if (!graph) return text.ToString();

            foreach (var name in new[] { "refs/heads/master", "refs/heads/side", "refs/heads/lone", "refs/heads/missing" })
                Line(text, $"RevParse({name})", Show(await git.RevParseCommitAsync(main, name, default)));
            foreach (var (name, id) in commits.Append(("absent", Absent)))
            {
                Line(text, $"RevParse({name})", Show(await git.RevParseCommitAsync(main, id, default)));
                Line(text, $"RevParse({name}^{{commit}})", Show(await git.RevParseCommitAsync(main, id + "^{commit}", default)));
                Line(text, $"HasObject({name})", (await git.HasObjectAsync(main, id, default))?.ToString() ?? "unknown");
                var time = await git.CommitTimeAsync(main, id, default);
                Line(text, $"CommitTime({name})", $"{time.Available} {time.CommitterUtc:O} {time.Reason}");
            }
            Line(text, "HasObject(short)", (await git.HasObjectAsync(main, commits[0].Id[..12], default))?.ToString() ?? "unknown");
            var shortTime = await git.CommitTimeAsync(main, commits[0].Id[..12], default);
            Line(text, "CommitTime(short)", $"{shortTime.Available} {shortTime.Reason}");
            foreach (var (ancestorName, ancestor) in commits)
                foreach (var (descendantName, descendant) in commits)
                    Line(text, $"IsAncestor({ancestorName}, {descendantName})",
                        (await git.IsAncestorAsync(main, ancestor, descendant, default))?.ToString() ?? "unknown");
            Line(text, "IsAncestor(absent, M)", (await git.IsAncestorAsync(main, Absent, commits[3].Id, default))?.ToString() ?? "unknown");
            Line(text, "IsAncestor(A, absent)", (await git.IsAncestorAsync(main, commits[0].Id, Absent, default))?.ToString() ?? "unknown");
            return text.ToString();
        }

        private string Show(Antiphon.Server.Application.Dtos.ProgressRevParse answer) =>
            $"{answer.Succeeded} {Name(answer.Sha)} {answer.Reason}";

        private string Name(string? id) =>
            id is null ? "" : commits.FirstOrDefault(commit => commit.Id == id).Name ?? "unnamed:" + id;

        private static void Line(StringBuilder text, string question, string answer) =>
            text.Append(question).Append(": ").Append(answer).Append('\n');
    }
}
