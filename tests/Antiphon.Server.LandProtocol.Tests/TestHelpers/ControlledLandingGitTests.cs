using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

[Category("Unit")]
public sealed class ControlledLandingGitTests
{
    /// <summary>A logic test proves a publication by reading the remote; after a deletion that must fail, not repeat the last answer.</summary>
    [Test]
    public async Task A_branch_deleted_on_the_remote_can_no_longer_be_read()
    {
        using var git = new ControlledLandingGit();
        git.RemoteTarget.ShouldBe(git.SeedSha);
        await git.RequiredAsync(git.Remote, "update-ref", "-d", git.TargetRef);
        Should.Throw<InvalidOperationException>(() => git.RemoteTarget);
        await Should.ThrowAsync<InvalidOperationException>(() => git.RequiredAsync(git.Remote, "rev-parse", git.TargetRef));
        await git.RequiredAsync(git.Remote, "update-ref", git.TargetRef, git.SeedSha);
        git.RemoteTarget.ShouldBe(git.SeedSha);
        git.RemoteSourceMissing = true;
        Should.Throw<InvalidOperationException>(() => { git.AssertRemoteSourceAsync(); });
    }

    [Test]
    [Arguments("")]
    [Arguments("stash")]
    [Arguments("stash pop --unexpected")]
    [Arguments("config --global user.name changed")]
    [Arguments("branch -D master")]
    [Arguments("commit-tree HEAD")]
    [Arguments("check-ref-format --unexpected refs/heads/master")]
    [Arguments("remote --unexpected get-url origin")]
    [Arguments("ls-remote --unexpected origin")]
    [Arguments("rev-parse --unexpected HEAD")]
    [Arguments("rev-parse --absolute-git-dir extra")]
    [Arguments("rev-parse --verify")]
    [Arguments("symbolic-ref --unexpected HEAD")]
    [Arguments("show-ref --exists refs/heads/master extra")]
    [Arguments("status --unexpected")]
    [Arguments("status --porcelain=v1 -z --untracked-files=all --ignore-submodules=none extra")]
    [Arguments("ls-files --unexpected")]
    [Arguments("ls-files -z extra")]
    [Arguments("ls-files --stage -z extra")]
    [Arguments("ls-tree -r -z --full-tree OID extra")]
    [Arguments("ls-tree -r -z --full-tree --unexpected")]
    [Arguments("-c core.safecrlf=false hash-object --")]
    [Arguments("-c core.safecrlf=false hash-object -w -- keep.txt")]
    [Arguments("-c core.safecrlf=false hash-object -- ../outside.txt")]
    [Arguments("-c core.safecrlf=true hash-object -- keep.txt")]
    [Arguments("worktree list --porcelain -z extra")]
    [Arguments("worktree remove --force -- SOURCE")]
    [Arguments("worktree remove -- SOURCE")]
    [Arguments("worktree lock SOURCE extra")]
    [Arguments("worktree lock OTHER")]
    [Arguments("fetch --force ENDPOINT refs/heads/master:refs/test/pin")]
    [Arguments("fetch --no-tags --no-write-fetch-head ENDPOINT refs/heads/master:refs/test/pin extra")]
    [Arguments("fetch --no-tags --no-write-fetch-head ENDPOINT refs/heads/master:--bad")]
    [Arguments("merge-base --unexpected --is-ancestor OID OID")]
    [Arguments("update-ref refs/heads/master OID OID extra")]
    [Arguments("update-ref --no-deref -d refs/heads/master OID extra")]
    [Arguments("rebase --abort extra")]
    [Arguments("-c rebase.autoStash=true -c rebase.updateRefs=false rebase OID")]
    [Arguments("nonsense rebase OID")]
    [Arguments("-c merge.autoStash=false merge --ff-only OID extra")]
    [Arguments("nonsense merge --ff-only OID")]
    [Arguments("diff --cached --unexpected")]
    [Arguments("diff-tree --no-commit-id --raw -r -z --no-abbrev --no-ext-diff --no-textconv --find-renames OID OID -- extra")]
    [Arguments("commit --amend -m changed")]
    [Arguments("commit --allow-empty -m changed extra")]
    [Arguments("checkout --force -b changed")]
    [Arguments("add --unexpected keep.txt")]
    [Arguments("add ../outside.txt")]
    [Arguments("push --force ENDPOINT OID:refs/heads/master")]
    [Arguments("push ENDPOINT missing-colon")]
    public async Task C475_UnsupportedArgumentsCannotSucceedOrMutate(string command)
    {
        using var git = new ControlledLandingGit();
        var args = command.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(a => a.Replace("SOURCE", git.Source).Replace("OTHER", git.Repository)
                .Replace("ENDPOINT", git.Remote.Replace('\\', '/')).Replace("OID", git.SeedSha)).ToArray();
        var callbacks = 0;
        git.BeforeCommand = (_, _) =>
        {
            callbacks++;
            return Task.FromResult<Antiphon.Server.Application.Dtos.LandingGitResult?>(new(0, "", ""));
        };
        var error = await Should.ThrowAsync<InvalidOperationException>(() =>
            git.RunOwnedAsync(git.Repository, args,
                (_, _, _) => { callbacks++; return Task.CompletedTask; }, CancellationToken.None));
        error.Message.ShouldStartWith("unsupported controlled git command:");
        git.UnknownCommands.ShouldHaveSingleItem().ShouldBe(error.Message);
        git.UnknownCommands.Clear();
        callbacks.ShouldBe(0);
        git.Trace.ShouldBeEmpty();
        git.OwnedTrace.ShouldBeEmpty();
        git.SourceHead.ShouldBe(git.SeedSha);
        git.TargetHead.ShouldBe(git.SeedSha);
        git.RemoteTarget.ShouldBe(git.SeedSha);
        Directory.Exists(git.Source).ShouldBeTrue();
    }

    /// <summary>
    /// The constructor materialises a real temp tree, so disposal MUST remove it; six of the
    /// fixtures in this file used to leave one behind per run (CARD-0475 review).
    /// </summary>
    [Test]
    public void C475_DisposeRemovesTheFixtureTree()
    {
        string root;
        using (var git = new ControlledLandingGit())
        {
            root = git.Root;
            Directory.Exists(root).ShouldBeTrue();
        }
        Directory.Exists(root).ShouldBeFalse();
    }

    [Test]
    public async Task C475_UnknownCommandsAreRejected()
    {
        var git = new ControlledLandingGit();
        // As the product does in a cleanup: every exception becomes an ordinary refusal.
        try { await git.RunAsync(git.Repository, ["definitely-not-a-git-command"], CancellationToken.None); }
        catch (Exception) { }
        Should.Throw<InvalidOperationException>(git.Dispose).Message.ShouldContain("definitely-not-a-git-command");
        Directory.Exists(git.Root).ShouldBeFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C688_UnregisterDropsHeadFilesWithoutTouchingSetAsideOrRecreatedPath(bool recreate)
    {
        using var git = new ControlledLandingGit();
        var aside = Path.Combine(git.Root, "source-set-aside");
        Directory.Move(git.Source, aside);
        if (recreate) await File.WriteAllTextAsync(git.Source, "new owner bytes");
        var observed = false;
        git.AfterCommand = (_, args, result) =>
        {
            if (args.Contains("--registration-only"))
            {
                observed = true;
                result.Succeeded.ShouldBe(!recreate);
                File.Exists(Path.Combine(git.SourceGitDirectory, "HEAD")).ShouldBe(recreate);
                File.ReadAllText(Path.Combine(aside, "keep.txt")).ShouldBe("seed\n");
            }
            return Task.CompletedTask;
        };
        var result = await git.UnregisterWorktreeAsync(git.Repository, git.Source, git.SourceGitDirectory, default);
        observed.ShouldBeTrue();
        result.Succeeded.ShouldBe(!recreate);
        var registrations = await git.RequiredAsync(git.Repository, "worktree", "list", "--porcelain", "-z");
        registrations.Contains(git.Source, StringComparison.Ordinal).ShouldBe(recreate);
        if (recreate) (await File.ReadAllTextAsync(git.Source)).ShouldBe("new owner bytes");
        else Directory.Exists(git.SourceGitDirectory).ShouldBeFalse();
        (await File.ReadAllTextAsync(Path.Combine(aside, "keep.txt"))).ShouldBe("seed\n");
    }

    // Debug 847c35c6 / Review c67d7aff (run 557cdb63, group 141): the refused delete was this fake's single no-follow
    // walk of the retired administrative entry, with no outer retry. A refusal now goes to the settled walk, which
    // walks again in full after one pause.
    [Test]
    public async Task C847_UnregisterWalksARefusedAdminEntryDeleteAgain()
    {
        using var git = new ControlledLandingGit();
        Directory.Move(git.Source, Path.Combine(git.Root, "source-set-aside"));
        var retired = Antiphon.Server.Infrastructure.Git.WorktreeSetAside.RetiredAdminPath(git.CommonDir, git.Source);
        var walks = new List<string>();
        var pauses = new List<TimeSpan>();
        git.AdminDeleteRenames = Antiphon.Server.Infrastructure.Git.WorktreeRenames.System with
        {
            Windows = true,
            // rc e4e44164 g134: the pause is real, as in production. A Windows scanner holding the freshly
            // written gitdir refuses the real walk too (32 at its disposition); without the wait every
            // remaining attempt raced it at once and the refusal escaped after the last one.
            Pause = pause =>
            {
                pauses.Add(pause);
                Thread.Sleep(pause);
            },
            DeleteTree = (path, preserve) =>
            {
                walks.Add(path);
                if (walks.Count == 1)
                    throw new IOException("no_follow_delete_failed: " + path + ": sharing violation", 32);
                Antiphon.Server.Infrastructure.Git.WorktreeNoFollowDelete.Delete(path, preserve);
            },
        };
        var result = await git.UnregisterWorktreeAsync(git.Repository, git.Source, git.SourceGitDirectory, default);
        result.Succeeded.ShouldBeTrue(result.Diagnostic);
        // Off Windows nothing else refuses, so exactly the injected walk is repeated. On Windows a real
        // scanner may refuse a later walk as well; each is then walked again in full after its pause.
        if (!OperatingSystem.IsWindows())
            walks.Count.ShouldBe(2, "the refused walk is run again in full");
        walks.Count.ShouldBeInRange(2, Antiphon.Server.Infrastructure.Git.WorktreeRenames.SharingAttempts);
        walks.ShouldAllBe(path => path == retired, "the refused walk is run again in full");
        pauses.Count.ShouldBe(walks.Count - 1, "one pause before each repeated walk");
        pauses.ShouldAllBe(pause => pause == Antiphon.Server.Infrastructure.Git.WorktreeRenames.SharingPause);
        Directory.Exists(retired).ShouldBeFalse();
        Directory.Exists(git.SourceGitDirectory).ShouldBeFalse();
    }

    [Test]
    public async Task C475_UnsupportedWorktreeOperationsAreRejected()
    {
        using var git = new ControlledLandingGit();
        var wt = new LandingProtocolHarness.ControlledWorktreeManager(git);
        await Should.ThrowAsync<InvalidOperationException>(() =>
            wt.CreateAsync(git.Repository, "card", "master", CancellationToken.None));
    }

    [Test]
    public async Task C475_SourceTargetRemoteAndPinsAreIndependent()
    {
        using var git = new ControlledLandingGit();
        var beforeTarget = git.TargetHead;
        var beforeRemote = git.RemoteTarget;
        await git.RequiredAsync(git.Source, "commit", "--allow-empty", "-m", "advance source");
        git.SourceHead.ShouldNotBe(beforeTarget);
        git.TargetHead.ShouldBe(beforeTarget);
        git.RemoteTarget.ShouldBe(beforeRemote);
        git.RemoteSource.ShouldBe(git.SeedSha);
    }

    [Test]
    public async Task VerificationDiffReadsOnlyThePinnedTrees()
    {
        using var git = new ControlledLandingGit();
        string[] Diff(string from, string to) =>
            ["diff-tree", "--no-commit-id", "--raw", "-r", "-z", "--no-abbrev", "--no-ext-diff",
                "--no-textconv", "--find-renames", from, to, "--"];
        const string path = "client/app.ts";
        Directory.CreateDirectory(Path.Combine(git.Source, "client"));
        await File.WriteAllTextAsync(Path.Combine(git.Source, path), "export {}");
        await git.RequiredAsync(git.Source, "add", path);
        await git.RequiredAsync(git.Source, "commit", "-m", "client");
        var blob = (await git.RequiredAsync(git.Source, "-c", "core.safecrlf=false", "hash-object", "--", path)).Trim();
        var zero = new string('0', 40);

        (await git.RequiredAsync(git.Repository, Diff(git.SeedSha, git.SourceHead)))
            .ShouldBe($":000000 100644 {zero} {blob} A\0{path}\0");
        (await git.RequiredAsync(git.Repository, Diff(git.SourceHead, git.SeedSha)))
            .ShouldBe($":100644 000000 {blob} {zero} D\0{path}\0");
        (await git.RequiredAsync(git.Repository, Diff(git.SourceHead, git.SourceHead))).ShouldBeEmpty();
        (await git.RunAsync(git.Repository, Diff(git.SeedSha, new string('f', 40)), default)).ExitCode.ShouldBe(128);
    }

    [Test]
    public async Task C475_QueryErrorsAreNotAbsence()
    {
        using var git = new ControlledLandingGit();
        git.SetShowRefExistsError(128);
        var result = await git.RunAsync(git.Repository, ["show-ref", "--exists", "refs/heads/missing"], CancellationToken.None);
        result.ExitCode.ShouldBe(128);
        result.ExitCode.ShouldNotBe(2);
    }

    [Test]
    public async Task C475_RunOwnedAwaitsTheStartedCallback()
    {
        using var git = new ControlledLandingGit();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var running = git.RunOwnedAsync(git.Source, ["commit", "--allow-empty", "-m", "x"],
            async (_, _, _) => { calls++; await gate.Task; }, CancellationToken.None);
        await Task.Delay(50);
        running.IsCompleted.ShouldBeFalse();
        git.SourceHead.ShouldBe(git.SeedSha);
        calls.ShouldBe(1);
        gate.SetResult();
        (await running).Succeeded.ShouldBeTrue();
        git.SourceHead.ShouldNotBe(git.SeedSha);
    }

    [Test]
    public async Task C475_PushOwnedAwaitsTheStartedCallback()
    {
        using var git = new ControlledLandingGit();
        var dest = await git.DestinationAsync(git.Repository, git.TargetRef, CancellationToken.None);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var before = git.RemoteTarget;
        var running = git.PushOwnedAsync(git.Repository, dest, git.SeedSha,
            async (_, _, _) => { calls++; await gate.Task; }, CancellationToken.None);
        await Task.Delay(50);
        running.IsCompleted.ShouldBeFalse();
        git.RemoteTarget.ShouldBe(before);
        calls.ShouldBe(1);
        gate.SetResult();
        (await running).Succeeded.ShouldBeTrue();
    }

    [Test]
    public async Task C711_PushRejectsNonFastForward()
    {
        using var git = new ControlledLandingGit();
        var dest = await git.DestinationAsync(git.Repository, git.TargetRef, CancellationToken.None);
        await git.RequiredAsync(git.Source, "commit", "--allow-empty", "-m", "d");
        var d = git.SourceHead;
        var pushed = await git.PushOwnedAsync(git.Repository, dest, d, static (_, _, _) => Task.CompletedTask, CancellationToken.None);
        pushed.ExitCode.ShouldBe(0);
        git.RemoteTarget.ShouldBe(d);

        var moved = git.AdvanceRemoteTarget();
        var rejected = await git.PushOwnedAsync(git.Repository, dest, d, static (_, _, _) => Task.CompletedTask, CancellationToken.None);
        rejected.ExitCode.ShouldBe(1);
        rejected.Diagnostic.ShouldBe("git_exit_1", "LandingGit passes on the exit code, not the words of Git");
        git.RemoteTarget.ShouldBe(moved);

        var older = await git.PushOwnedAsync(git.Repository, dest, git.SeedSha, static (_, _, _) => Task.CompletedTask, CancellationToken.None);
        older.ExitCode.ShouldBe(1);
        git.RemoteTarget.ShouldBe(moved);

        var source = await git.PushAsync(git.Repository, dest with { FullRef = git.SourceRef }, git.SeedSha, CancellationToken.None);
        source.ExitCode.ShouldBe(0);
    }
}
