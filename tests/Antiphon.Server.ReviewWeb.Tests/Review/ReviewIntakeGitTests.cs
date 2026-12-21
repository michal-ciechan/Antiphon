using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// <see cref="ReviewIntakeGit"/> against real git, and through it the "New review" local folder reading
/// (<see cref="ReviewIntakeResolver"/> over the real <see cref="LocalGitCodeHost"/>): a bare origin whose
/// default branch is <c>trunk</c> (neither <c>master</c> nor <c>main</c>, so only <c>origin/HEAD</c> can
/// name it), a clone on a feature branch two commits ahead, origin advanced by one commit and fetched,
/// and one uncommitted file. No model is configured, so the title is the head commit's subject. The
/// only children are git, in a throwaway folder that is deleted afterwards.
/// </summary>
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public class ReviewIntakeGitTests
{
    private const string Repo = "demo/widgets";

    [Test]
    public async Task A_clone_on_a_feature_branch_is_compared_with_the_branch_origin_HEAD_names()
    {
        using var world = await World.CreateAsync();
        var git = world.Git;
        var ct = CancellationToken.None;

        (await git.GetOriginDefaultRefAsync(world.Clone, ct)).ShouldBe("origin/trunk");
        var checkout = (await git.ListCheckoutsAsync(world.Clone, ct)).ShouldHaveSingleItem();
        ShouldBeSamePath(checkout.Path, world.Clone);
        checkout.Branch.ShouldBe("feature/login");
        checkout.IsMain.ShouldBeTrue();
        (await git.CountUncommittedFilesAsync(world.Clone, ct)).ShouldBe(1);
        (await git.BranchExistsAsync(world.Clone, "feature/login", ct)).ShouldBeTrue();
        (await git.BranchExistsAsync(world.Clone, "feature/logout", ct)).ShouldBeFalse();
        (await git.ListCommitSubjectsAsync(world.Clone, "origin/trunk", "feature/login", 30, ct))
            .ShouldBe(["Validate the password", "Add the login form"]);
        (await git.GetHeadShaAsync(world.Clone, ct)).ShouldBe(await world.RevParseAsync(world.Clone, "feature/login"));
        (await git.ListCheckoutsAsync(Path.Combine(world.Root, "no-such-folder"), ct)).ShouldBeEmpty();

        var read = await world.Resolver().ResolveAsync(Path.Combine(world.Clone, "src"), ReviewIntakeKnowledge.None, ct);

        read.Status.ShouldBe(ReviewIntakeStatus.Resolved, read.Problem);
        read.Source.ShouldBe(ReviewIntakeSource.Pattern);
        read.Kind.ShouldBe(ReviewIntakeKind.LocalFolder);
        var local = read.Local.ShouldNotBeNull();
        ShouldBeSamePath(local.Folder, world.Clone);
        local.Branch.ShouldBe("feature/login");
        local.CompareTo.ShouldBe("origin/trunk");
        local.Ahead.ShouldBe(2);
        local.Behind.ShouldBe(1);
        local.UncommittedFiles.ShouldBe(1);
        read.Repo.ShouldBe(Repo);
        read.BaseRef.ShouldBe("origin/trunk");
        read.HeadRef.ShouldBe("feature/login");
        read.Request.ShouldBe(new CreateReviewRunRequest(ReviewHost.Local, Repo, null, "origin/trunk", "feature/login", "Validate the password"));
        read.TitleSource.ShouldBe(ReviewIntakeTitleSource.HeadCommit);

        // A real repository, but not the configured one: it is refused, and nothing is read from it.
        var refused = await world.Resolver().ResolveAsync(world.Seed, ReviewIntakeKnowledge.None, ct);

        refused.Status.ShouldBe(ReviewIntakeStatus.Unresolved);
        refused.Kind.ShouldBe(ReviewIntakeKind.LocalFolder);
        refused.Request.ShouldBeNull();
        refused.Local.ShouldBeNull();
        refused.Repo.ShouldBeNull();
        refused.Problem.ShouldNotBeNull().ShouldContain("is not inside a repository configured under Review:CodeHosts:Repos");
    }

    [Test]
    public async Task A_folder_in_a_linked_worktree_reads_that_worktrees_branch_and_its_own_uncommitted_files()
    {
        using var world = await World.CreateAsync(withWorktree: true);
        var ct = CancellationToken.None;

        var checkouts = await world.Git.ListCheckoutsAsync(world.Clone, ct);
        checkouts.Select(c => (c.Branch, c.IsMain)).ShouldBe([("feature/login", true), ("fix/typo", false)]);
        ShouldBeSamePath(checkouts[1].Path, world.Worktree);
        (await world.Git.GetOriginDefaultRefAsync(world.Worktree, ct)).ShouldBe("origin/trunk");
        (await world.Git.CountUncommittedFilesAsync(world.Worktree, ct)).ShouldBe(0, "the untracked file is in the main checkout, not here");

        var read = await world.Resolver().ResolveAsync(Path.Combine(world.Worktree, "docs"), ReviewIntakeKnowledge.None, ct);

        read.Status.ShouldBe(ReviewIntakeStatus.Resolved, read.Problem);
        var local = read.Local.ShouldNotBeNull();
        ShouldBeSamePath(local.Folder, world.Worktree);
        local.Branch.ShouldBe("fix/typo");
        local.CompareTo.ShouldBe("origin/trunk");
        local.Ahead.ShouldBe(1);
        local.Behind.ShouldBe(1);
        local.UncommittedFiles.ShouldBe(0);
        read.Request.ShouldBe(new CreateReviewRunRequest(ReviewHost.Local, Repo, null, "origin/trunk", "fix/typo", "Fix a typo"),
            "the request names the worktree's branch; create resolves it from the configured path");
        read.Steps.Single(s => s.Name == ReviewIntakeResolver.FolderStep).Detail.ShouldContain($"a worktree of {Repo}");
    }

    /// <summary>
    /// CARD-2308 (R-1): the local host's bounded read answers a blob within the cap with its text, a blob over the byte budget or
    /// over the characters as over, and a path not in the commit as missing.
    /// </summary>
    [Test]
    public async Task C2308_the_local_host_bounded_read_caps_by_blob_size_and_characters()
    {
        using var repo = new ScratchGitRepo("c2308");
        await repo.CommitFileAsync("small.yaml", "a: 1\n");
        await repo.CommitFileAsync("big.yaml", new string('x', 100));
        var sha = (await repo.GitReadAsync("rev-parse", "HEAD")).Trim();
        ICodeHost host = new LocalGitCodeHost(new GitWorkspaceService(NullLogger<GitWorkspaceService>.Instance));
        var target = new CodeHostTarget("local", ReviewHost.Local, Repo, LocalPath: repo.Path);

        (await host.ReadBoundedFileAsync(target, sha, "small.yaml", 10, default)).ShouldBe(new CodeHostBoundedFile("a: 1\n", false));
        (await host.ReadBoundedFileAsync(target, sha, "big.yaml", 10, default)).ShouldBe(CodeHostBoundedFile.Over, "100 bytes is over 30");
        (await host.ReadBoundedFileAsync(target, sha, "big.yaml", 40, default)).ShouldBe(CodeHostBoundedFile.Over, "100 characters is over 40");
        (await host.ReadBoundedFileAsync(target, sha, "big.yaml", 100, default)).Text.ShouldBe(new string('x', 100));
        (await host.ReadBoundedFileAsync(target, sha, "missing.yaml", 10, default)).ShouldBe(CodeHostBoundedFile.Missing);
    }

    private static void ShouldBeSamePath(string actual, string expected)
    {
        var (a, e) = (Path.TrimEndingDirectorySeparator(Path.GetFullPath(actual)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(expected)));
        if (OperatingSystem.IsWindows())
            a.ShouldBe(e, StringCompareShould.IgnoreCase);
        else
            a.ShouldBe(e);
    }

    /// <summary>
    /// <c>seed</c> (where origin's commits are made), the bare <c>origin.git</c>, the clone <c>widgets</c> and,
    /// when asked for, its linked worktree <c>widgets-wt</c>, all under one temp folder deleted on dispose.
    /// </summary>
    private sealed class World : IDisposable
    {
        private readonly GitWorkspaceService _service = new(NullLogger<GitWorkspaceService>.Instance);

        private World(string root)
        {
            Root = root;
            Git = new ReviewIntakeGit(_service);
        }

        public string Root { get; }
        public string Seed => Path.Combine(Root, "seed");
        public string Origin => Path.Combine(Root, "origin.git");
        public string Clone => Path.Combine(Root, "widgets");
        public string Worktree => Path.Combine(Root, "widgets-wt");
        public ReviewIntakeGit Git { get; }

        public static async Task<World> CreateAsync(bool withWorktree = false)
        {
            var world = new World(Directory.CreateTempSubdirectory("antiphon-intake-git-").FullName);
            try
            {
                await world.BuildAsync(withWorktree);
                return world;
            }
            catch
            {
                world.Dispose();
                throw;
            }
        }

        public ReviewIntakeResolver Resolver()
        {
            var codeHosts = new ReviewCodeHostSettings { Repos = [new ReviewCodeHostRepo { Repo = Repo, LocalPath = Clone }] };
            codeHosts.ApplyDefaults();
            var hosts = Options.Create(codeHosts);
            return new ReviewIntakeResolver(
                hosts,
                Options.Create(new ReviewPollingSettings()),
                Options.Create(new ReviewAgentSettings()),
                Options.Create(new ReviewIntakeSettings()),
                new CodeHostRouter([new LocalGitCodeHost(_service)], hosts),
                Git,
                new CompletionChain([], Options.Create(new ReviewCompletionSettings()), NullLogger<CompletionChain>.Instance),
                NullLogger<ReviewIntakeResolver>.Instance);
        }

        public async Task<string> RevParseAsync(string repo, string revision) => (await GitAsync(repo, "rev-parse", revision)).Trim();

        public void Dispose() => GitFixtureCleanup.Delete(Root);

        private async Task BuildAsync(bool withWorktree)
        {
            Directory.CreateDirectory(Seed);
            await GitAsync(Seed, "init", "-b", "trunk");
            await IdentifyAsync(Seed);
            await CommitAsync(Seed, "README.md", "# Widgets\n", "Start the widgets");
            await GitAsync(Root, "clone", "--bare", Seed, Origin);

            await GitAsync(Root, "clone", Origin, Clone);
            await IdentifyAsync(Clone);
            if (withWorktree)
            {
                // Cut from trunk before origin moves, like the feature branch.
                await GitAsync(Clone, "worktree", "add", "-b", "fix/typo", Worktree, "trunk");
                await CommitAsync(Worktree, Path.Combine("docs", "guide.md"), "Widgets guide\n", "Fix a typo");
            }

            await GitAsync(Clone, "checkout", "-b", "feature/login");
            await CommitAsync(Clone, Path.Combine("src", "LoginForm.cs"), "class LoginForm { }\n", "Add the login form");
            await CommitAsync(Clone, Path.Combine("src", "Password.cs"), "class Password { }\n", "Validate the password");

            // Origin's default branch moves on by one commit, and the clone fetches it: behind by one.
            await CommitAsync(Seed, "CHANGELOG.md", "Unreleased\n", "Start a changelog");
            await GitAsync(Seed, "push", Origin, "trunk");
            await GitAsync(Clone, "fetch", "origin");

            await File.WriteAllTextAsync(Path.Combine(Clone, "notes.txt"), "not committed\n");
        }

        /// <summary>The identity is set in the repository itself: the fixture must not depend on the machine's git configuration.</summary>
        private static async Task IdentifyAsync(string repo)
        {
            await GitAsync(repo, "config", "user.name", "Intake Tests");
            await GitAsync(repo, "config", "user.email", "intake-tests@antiphon.local");
            await GitAsync(repo, "config", "commit.gpgsign", "false");
        }

        private static async Task CommitAsync(string repo, string relativePath, string content, string subject)
        {
            var file = Path.Combine(repo, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, content);
            await GitAsync(repo, "add", "--", relativePath);
            await GitAsync(repo, "commit", "-m", subject);
        }

        private static async Task<string> GitAsync(string directory, params string[] args)
        {
            var result = await ScratchGitRepo.GitInAsync(directory, args);
            result.Ok.ShouldBeTrue($"git {string.Join(' ', args)} in {directory}: {result.StdErr}");
            return result.StdOut;
        }
    }
}
