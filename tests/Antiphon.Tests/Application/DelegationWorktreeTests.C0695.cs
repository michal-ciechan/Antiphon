using System.Security.Cryptography;
using System.Text;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

public partial class DelegationWorktreeTests
{
    // CARD-0695: a restart during preparation can leave the task branch without a directory. The same task is prepared
    // again when the creation record proves whose branch it is; anything unproven is refused and nothing is removed.

    [Test]
    public async Task C0695_restart_between_the_branch_and_its_registration_prepares_the_task_again()
    {
        using var repo = new ScratchGitRepo("c0695-branch");
        var (service, first, head) = await PreparedAsync(repo);
        InterruptedWorktreeCreation.DiedBeforeRegistration(repo.WorktreeRoot, first.WorktreePath!);

        var retry = RetryOf(repo, first);
        await service.CreateForTaskAsync(retry, CancellationToken.None);

        retry.WorktreePath.ShouldBe(first.WorktreePath);
        retry.WorktreeBranch.ShouldBe(first.WorktreeBranch);
        retry.WorktreeBaseSha.ShouldBe(head);
        retry.WorktreeBaseRef.ShouldBe("master");
        File.Exists(Path.Combine(retry.WorktreePath!, "README.md")).ShouldBeTrue("full-checkout");
        (await RequiredGitAsync(retry.WorktreePath!, "status", "--porcelain")).ShouldBeEmpty("clean-checkout");
        (await RequiredGitAsync(retry.WorktreePath!, "symbolic-ref", "HEAD")).Trim()
            .ShouldBe("refs/heads/" + first.WorktreeBranch);
    }

    [Test]
    public async Task C0695_restart_before_the_final_save_with_the_folder_lost_prepares_the_task_again()
    {
        using var repo = new ScratchGitRepo("c0695-registered");
        var (service, first, head) = await PreparedAsync(repo);
        InterruptedWorktreeCreation.DiedBeforeFinalSave(repo.WorktreeRoot, first.WorktreePath!);
        DeleteTree(first.WorktreePath!);

        var retry = RetryOf(repo, first);
        await service.CreateForTaskAsync(retry, CancellationToken.None);

        retry.WorktreePath.ShouldBe(first.WorktreePath);
        retry.WorktreeBaseSha.ShouldBe(head);
        (await RequiredGitAsync(retry.WorktreePath!, "status", "--porcelain")).ShouldBeEmpty("clean-checkout");
        string.Join(' ', Directory.EnumerateDirectories(repo.WorktreeRoot).Select(Path.GetFileName).Order(StringComparer.Ordinal))
            .ShouldBe(".antiphon " + Path.GetFileName(first.WorktreePath), "no-staging-folder-left");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task C0695_a_kept_branch_with_commits_is_reattached_at_its_tip(bool registered)
    {
        using var repo = new ScratchGitRepo("c0695-commits");
        var (service, first, head) = await PreparedAsync(repo);
        var tip = await CommitWorkAsync(first.WorktreePath!);
        if (registered) DeleteTree(first.WorktreePath!);
        else InterruptedWorktreeCreation.LoseRegistrationAndDirectory(first.WorktreePath!);
        await repo.CommitFileAsync("later.md", "master moved\n");

        var retry = RetryOf(repo, first);
        await service.CreateForTaskAsync(retry, CancellationToken.None);

        (await RequiredGitAsync(retry.WorktreePath!, "rev-parse", "HEAD")).Trim().ShouldBe(tip, "commits-kept");
        File.Exists(Path.Combine(retry.WorktreePath!, "work.md")).ShouldBeTrue("committed-file-checked-out");
        retry.WorktreeBaseSha.ShouldBe(head, "the base is where the branch started, never its tip");
        retry.WorktreeBaseRef.ShouldBe("master");
    }

    [Test]
    public async Task C0695_the_base_stays_unknown_when_the_retry_selects_another_one()
    {
        using var repo = new ScratchGitRepo("c0695-base");
        await repo.CommitFileAsync("README.md", "base\n");
        await repo.GitAsync("branch", "feat/parent");
        var (service, _) = CreateService(repo);
        var first = NewTask(repo.Path, mergeTarget: "feat/parent");
        await service.CreateForTaskAsync(first, CancellationToken.None);
        InterruptedWorktreeCreation.LoseRegistrationAndDirectory(first.WorktreePath!);

        var retry = RetryOf(repo, first);
        (await service.CreateForTaskAsync(retry, CancellationToken.None)).ShouldBeNull();

        Directory.Exists(retry.WorktreePath).ShouldBeTrue();
        retry.WorktreeBaseRef.ShouldBeNull("adopt-keeps-base-unknown");
        retry.WorktreeBaseSha.ShouldBeNull("adopt-keeps-base-unknown");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task C0695_a_restart_during_the_reattach_keeps_the_commits(bool folderLeft)
    {
        using var repo = new ScratchGitRepo("c0695-again");
        var (service, first, head) = await PreparedAsync(repo);
        var tip = await CommitWorkAsync(first.WorktreePath!);
        InterruptedWorktreeCreation.LoseRegistrationAndDirectory(first.WorktreePath!);
        await service.CreateForTaskAsync(RetryOf(repo, first), CancellationToken.None);
        InterruptedWorktreeCreation.Simulate(repo.WorktreeRoot, first.WorktreePath!);
        if (!folderLeft) DeleteTree(first.WorktreePath!);

        var retry = RetryOf(repo, first);
        await service.CreateForTaskAsync(retry, CancellationToken.None);

        (await RequiredGitAsync(retry.WorktreePath!, "rev-parse", "HEAD")).Trim().ShouldBe(tip, "commits-kept");
        (await RequiredGitAsync(retry.WorktreePath!, "status", "--porcelain")).ShouldBeEmpty("clean-checkout");
        retry.WorktreeBaseSha.ShouldBe(head);
    }

    // Each case is something that could lose or misattribute git work, or a fact that could not be read.
    [Test]
    // No registration: only the branch and the creation record are left.
    [Arguments("rewritten-branch", "does not descend from")]
    [Arguments("origin-ahead", "commits this repository's branch does not")]
    [Arguments("branch-elsewhere", "is checked out in")]
    [Arguments("no-record", "no creation record")]
    [Arguments("record-of-another-branch", "the creation record names branch")]
    [Arguments("other-start-commit", "must start at")]
    [Arguments("moved-registration", "still exists but does not point at")]
    [Arguments("half-made-registration-with-index", "still exists but does not point at")]
    [Arguments("file-at-path", "is not a directory")]
    // Registered, directory gone.
    [Arguments("operator-lock", "is locked (operator hold)")]
    [Arguments("detached-head", "not on refs/heads/")]
    [Arguments("branch-deleted", "does not resolve to a commit")]
    [Arguments("index-missing", "has no index")]
    [Arguments("root-gone", "no creation record")]
    // Interrupted add: today's recovery deletes the registration, so its private state must be proven empty.
    [Arguments("interrupted-staged", "staged content that differs")]
    [Arguments("interrupted-merge", "MERGE_HEAD")]
    [Arguments("interrupted-private-ref", "private refs")]
    [Arguments("interrupted-detached-commit", "names commit")]
    [Arguments("interrupted-unreadable-index", "could not be compared")]
    public async Task C0695_unproven_recovery_is_refused_and_removes_nothing(string scenario, string reason)
    {
        using var repo = new ScratchGitRepo("c0695-refuse");
        var (service, first, head) = await PreparedAsync(repo);
        var retry = RetryOf(repo, first);
        await ArrangeAsync(scenario, repo, first, retry, head);
        var before = await SnapshotAsync(repo, first.WorktreePath!);

        var refused = await Should.ThrowAsync<ConflictException>(
            () => service.CreateForTaskAsync(retry, CancellationToken.None));

        refused.Message.ShouldContain(reason);
        refused.Message.ShouldContain("nothing removed");
        refused.Message.ShouldContain("then retry the task", customMessage: "the refusal names the way out");
        (await SnapshotAsync(repo, first.WorktreePath!)).ShouldBe(before, "refusal-removes-nothing");
        retry.WorktreePath.ShouldBeNull();
        retry.WorktreeBranch.ShouldBeNull();
    }

    [Test]
    public async Task C0695_a_failed_rebuild_leaves_no_partial_folder_to_adopt()
    {
        using var repo = new ScratchGitRepo("c0695-rebuild");
        var (service, first, _) = await PreparedAsync(repo);
        var admin = InterruptedWorktreeCreation.AdminDirectory(first.WorktreePath!);
        var index = Path.Combine(admin, "index");
        var kept = await File.ReadAllBytesAsync(index);
        DeleteTree(first.WorktreePath!);
        await File.WriteAllTextAsync(index, "not an index");

        var retry = RetryOf(repo, first);
        (await Should.ThrowAsync<ConflictException>(() => service.CreateForTaskAsync(retry, CancellationToken.None)))
            .Message.ShouldContain("could not be restored from its registration");

        Directory.Exists(first.WorktreePath).ShouldBeFalse("a partial checkout would be adopted by the next dispatch");
        Directory.Exists(admin).ShouldBeTrue("registration-kept");
        await File.WriteAllBytesAsync(index, kept);
        await service.CreateForTaskAsync(retry, CancellationToken.None);
        (await RequiredGitAsync(retry.WorktreePath!, "status", "--porcelain")).ShouldBeEmpty("clean-checkout");
    }

    [Test]
    public void C0695_a_path_that_cannot_be_read_is_not_a_missing_folder()
    {
        using var parent = new TemporaryDirectory("c0695-unreadable");
        var path = Path.Combine(parent.Path, "card-task-deadbeef");
        WorktreeManager.DescribeUnusablePath(path).ShouldBeNull("absent");
        if (OperatingSystem.IsWindows())
        {
            WorktreeNoFollowDelete.WindowsAttributeError.Value = _ => 5;
            try { WorktreeManager.DescribeUnusablePath(path).ShouldNotBeNull().ShouldContain("could not be read"); }
            finally { WorktreeNoFollowDelete.WindowsAttributeError.Value = null; }
            return;
        }

        var mode = File.GetUnixFileMode(parent.Path);
        File.SetUnixFileMode(parent.Path, UnixFileMode.None);
        try { WorktreeManager.DescribeUnusablePath(path).ShouldNotBeNull().ShouldContain("could not be read"); }
        finally { File.SetUnixFileMode(parent.Path, mode); }
    }

    [Test]
    public async Task C0695_a_kept_branch_another_task_records_is_refused()
    {
        using var repo = new ScratchGitRepo("c0695-owner");
        var (_, first, head) = await PreparedAsync(repo);
        InterruptedWorktreeCreation.LoseRegistrationAndDirectory(first.WorktreePath!);
        var settings = Options.Create(new GitSettings
        {
            WorktreeBasePath = repo.WorktreeRoot, WorktreeAddTimeoutSeconds = 180, DefaultBranch = "master",
        });
        var git = new LandingGit();
        var leases = new RepositoryMutationLease(git);
        var store = new BranchOwnerStore { Other = Guid.NewGuid() };
        var service = new DelegationWorktreeService(
            new WorktreeManager(settings, TimeProvider.System, NullLogger<WorktreeManager>.Instance, null, leases, git),
            new GitService(NullLogger<GitService>.Instance), NullLogger<DelegationWorktreeService>.Instance,
            new GitWorkspaceService(NullLogger<GitWorkspaceService>.Instance), leases, git, gitSettings: settings, store: store);

        var retry = RetryOf(repo, first);
        var refused = await Should.ThrowAsync<ConflictException>(
            () => service.CreateForTaskAsync(retry, CancellationToken.None));
        refused.Message.ShouldContain($"belongs to task {store.Other:N}");
        refused.Message.ShouldContain("nothing removed");
        Directory.Exists(first.WorktreePath).ShouldBeFalse();
        (await repo.GitReadAsync("rev-parse", "refs/heads/" + first.WorktreeBranch)).Trim().ShouldBe(head);

        store.Other = null;
        await service.CreateForTaskAsync(retry, CancellationToken.None);
        store.Asked.ShouldBe([(retry.Id, first.WorktreeBranch!), (retry.Id, first.WorktreeBranch!)]);
        Directory.Exists(retry.WorktreePath).ShouldBeTrue();
    }

    private static async Task<(DelegationWorktreeService Service, AgentTask First, string Head)> PreparedAsync(ScratchGitRepo repo)
    {
        await repo.CommitFileAsync("README.md", "base\n");
        var head = (await repo.GitReadAsync("rev-parse", "HEAD")).Trim();
        var (service, _) = CreateService(repo);
        var first = NewTask(repo.Path, mergeTarget: null);
        await service.CreateForTaskAsync(first, CancellationToken.None);
        return (service, first, head);
    }

    // The restart lost the claim transaction, so the row the next dispatch reads has no worktree recorded.
    private static AgentTask RetryOf(ScratchGitRepo repo, AgentTask first)
    {
        var retry = NewTask(repo.Path, mergeTarget: null);
        retry.Id = first.Id;
        return retry;
    }

    private static async Task<string> CommitWorkAsync(string worktree, string name = "work.md")
    {
        await File.WriteAllTextAsync(Path.Combine(worktree, name), "work\n");
        await RequiredGitAsync(worktree, "add", name);
        await RequiredGitAsync(worktree, "commit", "-m", "work");
        return (await RequiredGitAsync(worktree, "rev-parse", "HEAD")).Trim();
    }

    private static async Task ArrangeAsync(string scenario, ScratchGitRepo repo, AgentTask first, AgentTask retry, string head)
    {
        var path = first.WorktreePath!;
        var refName = "refs/heads/" + first.WorktreeBranch;
        var admin = InterruptedWorktreeCreation.AdminDirectory(path);
        var tree = (await repo.GitReadAsync("rev-parse", "HEAD^{tree}")).Trim();
        void Interrupt()
        {
            InterruptedWorktreeCreation.Simulate(repo.WorktreeRoot, path);
            DeleteTree(path);
        }

        switch (scenario)
        {
            case "rewritten-branch":
                InterruptedWorktreeCreation.LoseRegistrationAndDirectory(path);
                await repo.GitAsync("update-ref", refName,
                    (await repo.GitReadAsync("commit-tree", tree, "-m", "unrelated")).Trim());
                break;
            case "origin-ahead":
                InterruptedWorktreeCreation.LoseRegistrationAndDirectory(path);
                await repo.GitAsync("update-ref", "refs/remotes/origin/" + first.WorktreeBranch,
                    (await repo.GitReadAsync("commit-tree", tree, "-p", head, "-m", "published")).Trim());
                break;
            case "branch-elsewhere":
                InterruptedWorktreeCreation.LoseRegistrationAndDirectory(path);
                // Outside the managed root: a checkout under it is adopted by the listing instead.
                await repo.GitAsync("worktree", "add", Path.Combine(repo.Path, ".git", "elsewhere"), first.WorktreeBranch!);
                break;
            case "no-record":
                InterruptedWorktreeCreation.LoseRegistrationAndDirectory(path);
                File.Delete(Directory.EnumerateFiles(RecordFolder(repo), "*.json").Single());
                break;
            case "record-of-another-branch":
                InterruptedWorktreeCreation.LoseRegistrationAndDirectory(path);
                InterruptedWorktreeCreation.EditRecord(repo.WorktreeRoot, path, node => node["branch"] = "feat/card-other");
                break;
            case "other-start-commit":
                InterruptedWorktreeCreation.LoseRegistrationAndDirectory(path);
                await repo.CommitFileAsync("later.md", "later\n");
                retry.WorktreeBaseRequestedRef = (await repo.GitReadAsync("rev-parse", "HEAD")).Trim();
                break;
            case "moved-registration":
                DeleteTree(path);
                await File.WriteAllTextAsync(Path.Combine(admin, "gitdir"), Path.Combine(repo.WorktreeRoot, "moved", ".git") + "\n");
                await File.WriteAllTextAsync(Path.Combine(admin, "HEAD"), head + "\n");
                break;
            case "half-made-registration-with-index":
                InterruptedWorktreeCreation.DiedBeforeFinalSave(repo.WorktreeRoot, path);
                DeleteTree(path);
                File.Delete(Path.Combine(admin, "gitdir"));
                break;
            case "file-at-path":
                InterruptedWorktreeCreation.LoseRegistrationAndDirectory(path);
                await File.WriteAllTextAsync(path, "someone's file");
                break;
            case "operator-lock":
                await repo.GitAsync("worktree", "lock", "--reason", "operator hold", path);
                DeleteTree(path);
                break;
            case "detached-head":
                await RequiredGitAsync(path, "checkout", "--detach");
                DeleteTree(path);
                break;
            case "branch-deleted":
                DeleteTree(path);
                await repo.GitAsync("update-ref", "-d", refName);
                break;
            case "index-missing":
                DeleteTree(path);
                File.Delete(Path.Combine(admin, "index"));
                break;
            case "root-gone":
                DeleteTree(repo.WorktreeRoot);
                break;
            case "interrupted-staged":
                await File.WriteAllTextAsync(Path.Combine(path, "staged.md"), "staged\n");
                await RequiredGitAsync(path, "add", "staged.md");
                Interrupt();
                break;
            case "interrupted-merge":
                await File.WriteAllTextAsync(Path.Combine(admin, "MERGE_HEAD"), head + "\n");
                Interrupt();
                break;
            case "interrupted-private-ref":
                await RequiredGitAsync(path, "update-ref", "refs/worktree/keep", "HEAD");
                Interrupt();
                break;
            case "interrupted-detached-commit":
                await RequiredGitAsync(path, "checkout", "--detach");
                await CommitWorkAsync(path);
                await RequiredGitAsync(path, "checkout", first.WorktreeBranch!);
                Interrupt();
                break;
            case "interrupted-unreadable-index":
                await File.WriteAllTextAsync(Path.Combine(admin, "index"), "not an index");
                Interrupt();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null);
        }
    }

    private static string RecordFolder(ScratchGitRepo repo) => Path.Combine(repo.WorktreeRoot, ".antiphon", "worktrees");

    /// <summary>Every ref, registration, registration file and creation record, and what is at the worktree path.</summary>
    private static async Task<string> SnapshotAsync(ScratchGitRepo repo, string worktreePath)
    {
        var text = new StringBuilder();
        text.AppendLine(await repo.GitReadAsync("for-each-ref"));
        text.AppendLine(await repo.GitReadAsync("worktree", "list", "--porcelain"));
        foreach (var folder in new[] { Path.Combine(repo.Path, ".git", "worktrees"), RecordFolder(repo) }.Where(Directory.Exists))
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
                text.AppendLine(file + " " + Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(file))));
        text.AppendLine($"file={File.Exists(worktreePath)} directory={Directory.Exists(worktreePath)}");
        return text.ToString();
    }

    private sealed class BranchOwnerStore : IDelegationWorktreeStore
    {
        public Guid? Other { get; set; }
        public List<(Guid, string)> Asked { get; } = [];
        public Task<string?> FindProjectBaseBranchAsync(Guid projectId, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<string?> FindCardIdentifierAsync(Guid cardId, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<bool> IsParkedAsync(Guid taskId, CancellationToken ct) => Task.FromResult(false);
        public Task<Guid?> FindOtherBranchOwnerAsync(Guid taskId, string branch, CancellationToken ct)
        {
            Asked.Add((taskId, branch));
            return Task.FromResult(Other);
        }
    }
}
