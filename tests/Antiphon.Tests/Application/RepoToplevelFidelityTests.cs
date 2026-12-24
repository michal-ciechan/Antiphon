using Antiphon.Server.Application.Services;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

// The agent task tests answer DelegationWorkspaceResolver's git question (which checkout is this directory in?) from
// FakeRepoToplevel, an adapter over the shared InMemoryGitRepository model. This contract asks the production resolver,
// which runs git, and the fake about the same real directories and requires the same answers. Each checkout root holds a
// root.txt naming it, so an answer is compared by the checkout it points at, not by how the host spells the temp path.
// Not covered, on purpose: that spelling (the fake returns the root as declared) and links, which git follows and the
// fake does not; the second test pins that difference.
[Category("Integration")]
[ParallelLimiter<GitProcessSpawnLimit>]
public sealed class RepoToplevelFidelityTests
{
    private const string None = "none";

    private readonly DelegationWorkspaceResolver _real = new(NullLogger<DelegationWorkspaceResolver>.Instance);
    private readonly FakeRepoToplevel _git = new();

    [Test]
    public async Task every_directory_is_in_the_same_checkout()
    {
        using var repo = new ScratchGitRepo("repo-toplevel");
        var main = repo.Path;
        var nested = Path.Combine(repo.Path, "nested");
        var linked = Path.Combine(repo.WorktreeRoot, "linked");
        var bare = Folder(repo.WorktreeRoot, "bare");
        await repo.CommitFileAsync("root.txt", "main");
        await repo.GitAsync("worktree", "add", "-q", "-b", "linked", linked);
        await repo.GitAsync("init", "-q", "-b", "master", nested);
        await repo.GitAsync("init", "-q", "--bare", bare);
        Declare(main, "main");
        Declare(nested, "nested");
        Declare(linked, "linked");

        var cases = new List<(string Name, string Directory, string Expected)>
        {
            ("a checkout root", main, "main"),
            ("a root with a trailing separator", main + Path.DirectorySeparatorChar, "main"),
            ("a folder in a checkout", Folder(main, "src", "deep"), "main"),
            ("a repository inside a checkout", nested, "nested"),
            ("a folder in the inner repository", Folder(nested, "src"), "nested"),
            ("a linked worktree", linked, "linked"),
            ("a folder in a linked worktree", Folder(linked, "src"), "linked"),
            ("a git directory", Path.Combine(main, ".git"), None),
            ("a folder in a git directory", Path.Combine(main, ".git", "refs"), None),
            ("a bare repository", bare, None),
            ("a plain folder", Folder(repo.WorktreeRoot, "plain"), None),
            ("a missing folder", Path.Combine(main, "missing"), None),
        };
        // Elsewhere another case is another directory.
        if (OperatingSystem.IsWindows())
            cases.Add(("a checkout root in another case", main.ToUpperInvariant(), "main"));

        var fake = _git.CreateResolver();
        foreach (var (name, directory, expected) in cases)
        {
            Named(await _real.GetRepoToplevelAsync(directory, CancellationToken.None)).ShouldBe(expected, "git: " + name);
            Named(await fake.GetRepoToplevelAsync(directory, CancellationToken.None)).ShouldBe(expected, "the fake: " + name);
        }
    }

    [Test]
    public async Task only_git_follows_a_link_into_a_checkout()
    {
        using var repo = new ScratchGitRepo("repo-toplevel-link");
        Declare(repo.Path, "main");
        using var link = DirectoryLink.TryCreate(Path.Combine(repo.WorktreeRoot, "link"), Folder(repo.Path, "src"));
        if (link is null) { Skip.Test("This host cannot create a directory junction or symbolic link."); return; }

        Named(await _real.GetRepoToplevelAsync(link.Path, CancellationToken.None)).ShouldBe("main");
        Named(await _git.CreateResolver().GetRepoToplevelAsync(link.Path, CancellationToken.None)).ShouldBe(
            None, "a test that resolves a workspace through a link must keep the production resolver");
    }

    [Test]
    public async Task a_canceled_caller_is_told_so()
    {
        using var repo = new ScratchGitRepo("repo-toplevel-cancel");
        Declare(repo.Path, "main");
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();

        foreach (var resolver in new[] { _real, _git.CreateResolver() })
        {
            await Should.ThrowAsync<OperationCanceledException>(() => resolver.GetRepoToplevelAsync(repo.Path, canceled.Token));
            (await resolver.GetRepoToplevelAsync(Path.Combine(repo.Path, "missing"), canceled.Token))
                .ShouldBeNull("git never starts in a missing folder, so there is nothing to cancel");
            Named(await resolver.GetRepoToplevelAsync(repo.Path, CancellationToken.None))
                .ShouldBe("main", "a canceled question leaves the resolver usable");
        }
    }

    /// <summary>Tells the fake that <paramref name="root"/> is a checkout and names it on disk for both resolvers.</summary>
    private void Declare(string root, string name)
    {
        File.WriteAllText(Path.Combine(root, "root.txt"), name);
        _git.AddCheckout(root);
    }

    private static string Folder(params string[] parts) => Directory.CreateDirectory(Path.Combine(parts)).FullName;

    /// <summary>The checkout an answer points at, read from the root.txt at its root.</summary>
    private static string Named(string? toplevel) =>
        toplevel is null ? None : File.ReadAllText(Path.Combine(toplevel, "root.txt"));
}
