using Antiphon.Server.Application.Dtos;
using System.Security.Cryptography;
using System.Text;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Tests.Infrastructure;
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

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task C0695_a_second_restart_before_the_final_save_keeps_the_recorded_base(bool rebuilt)
    {
        using var repo = new ScratchGitRepo("c0695-second");
        var (service, first, head) = await PreparedAsync(repo);
        var tip = await CommitWorkAsync(first.WorktreePath!);
        if (rebuilt)
        {
            InterruptedWorktreeCreation.DiedBeforeFinalSave(repo.WorktreeRoot, first.WorktreePath!);
            DeleteTree(first.WorktreePath!);
        }
        else
        {
            InterruptedWorktreeCreation.LoseRegistrationAndDirectory(first.WorktreePath!);
        }
        await service.CreateForTaskAsync(RetryOf(repo, first), CancellationToken.None);
        InterruptedWorktreeCreation.DiedBeforeFinalSave(repo.WorktreeRoot, first.WorktreePath!);

        var retry = RetryOf(repo, first);
        await service.CreateForTaskAsync(retry, CancellationToken.None);

        (await RequiredGitAsync(retry.WorktreePath!, "rev-parse", "HEAD")).Trim().ShouldBe(tip, "commits-kept");
        retry.WorktreeBaseRef.ShouldBe("master");
        retry.WorktreeBaseSha.ShouldBe(head, "the base is where the branch started, never its tip");
    }

    // What a kill leaves when `git worktree add`, or this recovery's own removal, stops part-way.
    [Test]
    [Arguments("no-head-yet")]
    [Arguments("no-head-yet-empty-folder")]
    [Arguments("no-head-yet-empty-commondir")]
    [Arguments("no-head-yet-no-folder")]
    [Arguments("only-the-lock-and-an-empty-folder")]
    [Arguments("only-an-empty-folder")]
    [Arguments("removal-after-the-rename")]
    public async Task C0695_a_creation_stopped_part_way_is_prepared_again(string leftover)
    {
        using var repo = new ScratchGitRepo("c0695-partway");
        var (service, first, head) = await PreparedAsync(repo);
        var path = first.WorktreePath!;
        var admin = InterruptedWorktreeCreation.Simulate(repo.WorktreeRoot, path);
        void Keep(params string[] names)
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(admin).Where(e => !names.Contains(Path.GetFileName(e))).ToArray())
                if (Directory.Exists(entry)) DeleteTree(entry);
                else File.Delete(entry);
        }

        switch (leftover)
        {
            case "no-head-yet": Keep("locked", "gitdir", "commondir"); break;
            case "no-head-yet-empty-folder": Keep("locked", "gitdir", "commondir"); File.Delete(Path.Combine(path, ".git")); break;
            case "no-head-yet-empty-commondir":
                Keep("locked", "gitdir", "commondir");
                await File.WriteAllTextAsync(Path.Combine(admin, "commondir"), "");
                // git lists no worktree of the repository at all now, so other tasks are stopped as well.
                await service.CreateForTaskAsync(NewTask(repo.Path, mergeTarget: null), CancellationToken.None);
                break;
            case "no-head-yet-no-folder": Keep("locked", "gitdir", "commondir"); DeleteTree(path); break;
            case "only-the-lock-and-an-empty-folder": Keep("locked"); File.Delete(Path.Combine(path, ".git")); break;
            case "only-an-empty-folder": DeleteTree(admin); File.Delete(Path.Combine(path, ".git")); break;
            case "removal-after-the-rename":
                await Should.ThrowAsync<OperationCanceledException>(() => ServiceWith(repo, renames: WorktreeRenames.System with
                {
                    MoveDirectory = (source, destination) =>
                    {
                        Directory.Move(source, destination);
                        throw new OperationCanceledException("killed");
                    },
                }).CreateForTaskAsync(RetryOf(repo, first), CancellationToken.None));
                Directory.Exists(path).ShouldBeFalse("the folder goes in one step");
                break;
        }

        var retry = RetryOf(repo, first);
        await service.CreateForTaskAsync(retry, CancellationToken.None);

        retry.WorktreePath.ShouldBe(path);
        retry.WorktreeBaseSha.ShouldBe(head);
        File.Exists(Path.Combine(path, "README.md")).ShouldBeTrue("full-checkout");
        (await RequiredGitAsync(path, "status", "--porcelain")).ShouldBeEmpty("clean-checkout");
        Directory.EnumerateDirectories(repo.WorktreeRoot, ".r-*").ShouldBeEmpty("nothing-left-aside");
    }

    // The recovery deletes the entries of that folder one by one.
    [Test]
    public async Task C2838_a_mount_in_the_folder_left_aside_keeps_all_of_it()
    {
        using var repo = new ScratchGitRepo("c2838-aside");
        var (service, first, _) = await PreparedAsync(repo);
        InterruptedWorktreeCreation.Simulate(repo.WorktreeRoot, first.WorktreePath!);
        var aside = "";
        await Should.ThrowAsync<OperationCanceledException>(() => ServiceWith(repo, renames: WorktreeRenames.System with
        {
            MoveDirectory = (source, destination) =>
            {
                Directory.Move(source, aside = destination);
                throw new OperationCanceledException("killed");
            },
        }).CreateForTaskAsync(RetryOf(repo, first), CancellationToken.None));
        foreach (var name in new[] { "a", "z" }) await File.WriteAllTextAsync(Path.Combine(aside, name), name);
        using var mount = TestMount.AttachOrSkip(Path.Combine(repo.Path, ".git"), "volume", Path.Combine(aside, "m"));
        var before = Directory.GetFileSystemEntries(aside, "*", SearchOption.AllDirectories);

        (await Should.ThrowAsync<ConflictException>(() => service.CreateForTaskAsync(RetryOf(repo, first), CancellationToken.None)))
            .Message.ShouldContain("no_follow_mount: " + mount.Target);

        Directory.GetFileSystemEntries(aside, "*", SearchOption.AllDirectories).ShouldBe(before, ignoreOrder: true);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C0695_an_untouched_branch_is_made_again_when_the_task_starts_elsewhere(bool withCommits)
    {
        using var repo = new ScratchGitRepo("c0695-moved-start");
        var (service, first, _) = await PreparedAsync(repo);
        var tip = withCommits ? await CommitWorkAsync(first.WorktreePath!) : null;
        InterruptedWorktreeCreation.DiedBeforeRegistration(repo.WorktreeRoot, first.WorktreePath!);
        await repo.CommitFileAsync("later.md", "later\n");
        var wanted = (await repo.GitReadAsync("rev-parse", "HEAD")).Trim();
        var retry = RetryOf(repo, first);
        retry.WorktreeBaseRequestedRef = wanted;

        if (withCommits)
        {
            (await Should.ThrowAsync<ConflictException>(() => service.CreateForTaskAsync(retry, CancellationToken.None)))
                .Message.ShouldContain("must start at");
            (await repo.GitReadAsync("rev-parse", "refs/heads/" + first.WorktreeBranch)).Trim().ShouldBe(tip, "commits-kept");
            return;
        }
        await service.CreateForTaskAsync(retry, CancellationToken.None);
        (await RequiredGitAsync(retry.WorktreePath!, "rev-parse", "HEAD")).Trim().ShouldBe(wanted);
        retry.WorktreeBaseSha.ShouldBe(wanted);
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
    [Arguments("rewritten-interrupted-branch", "does not descend from")]
    [Arguments("rewritten-published-branch", "dispatch the work as a new task")]
    [Arguments("interrupted-other-start-with-commits", "must start at")]
    [Arguments("moved-folder", "still exists but does not point at")]
    [Arguments("folder-with-files", "Worktree path already exists")]
    [Arguments("moved-registration", "still exists but does not point at")]
    [Arguments("half-made-registration-with-index", "still exists but does not point at")]
    [Arguments("file-at-path", "is not a directory")]
    [Arguments("branch-lock", "was stopped while it did")]
    // Registered, directory gone.
    [Arguments("operator-lock", "is locked (operator hold)")]
    [Arguments("detached-head", "not on refs/heads/")]
    [Arguments("branch-deleted", "does not resolve to a commit")]
    [Arguments("index-missing", "has no index")]
    [Arguments("root-gone", "no creation record")]
    [Arguments("registered-rewritten-interrupted-branch", "does not descend from")]
    // Interrupted add: today's recovery deletes the registration, so its private state must be proven empty.
    [Arguments("interrupted-staged", "staged content that differs")]
    [Arguments("interrupted-merge", "MERGE_HEAD")]
    [Arguments("interrupted-private-ref", "private refs")]
    [Arguments("interrupted-detached-commit", "names commit")]
    [Arguments("interrupted-unreadable-index", "could not be compared")]
    [Arguments("interrupted-files-without-git", "holds files but no .git")]
    [Arguments("interrupted-other-repository", "is not this creation's .git file")]
    [Arguments("interrupted-other-worktree", "is not this creation's .git file")]
    [Arguments("interrupted-folder-is-a-link", "is a link")]
    [Arguments("interrupted-no-head-with-files", "its HEAD is not on")]
    [Arguments("interrupted-moved-branch", "not at its starting commit")]
    [Arguments("interrupted-unlocked-without-index", "not a complete checkout")]
    [Arguments("interrupted-held-elsewhere", "is checked out in another worktree")]
    [Arguments("interrupted-registered-twice", "is registered 2 times")]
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

    // Runs exactly the commands of each refusal, one line at a time, and prepares the task again.
    [Test]
    [Arguments("rewritten-branch", 0)]
    [Arguments("rewritten-branch", 1)]
    [Arguments("rewritten-interrupted-branch", 0)]
    [Arguments("rewritten-interrupted-branch", 1)]
    [Arguments("rewritten-published-branch", 0)]
    [Arguments("origin-ahead", 0)]
    [Arguments("branch-elsewhere", 0)]
    [Arguments("no-record", 0)]
    [Arguments("no-record", 1)]
    [Arguments("record-of-another-branch", 0)]
    [Arguments("record-of-another-branch", 1)]
    [Arguments("other-start-commit", 0)]
    [Arguments("other-start-commit", 1)]
    [Arguments("interrupted-other-start-with-commits", 0)]
    [Arguments("interrupted-other-start-with-commits", 1)]
    [Arguments("moved-folder", 0)]
    [Arguments("moved-folder-elsewhere", 0)]
    [Arguments("folder-with-files", 0)]
    [Arguments("moved-registration", 0)]
    [Arguments("half-made-registration-with-index", 0)]
    [Arguments("file-at-path", 0)]
    [Arguments("branch-lock", 0)]
    [Arguments("operator-lock", 0)]
    [Arguments("detached-head", 0)]
    [Arguments("branch-deleted", 0)]
    [Arguments("index-missing", 0)]
    [Arguments("root-gone", 0)]
    [Arguments("registered-rewritten-interrupted-branch", 0)]
    [Arguments("registered-unreadable-index", 0)]
    [Arguments("interrupted-staged", 0)]
    [Arguments("interrupted-merge", 0)]
    [Arguments("interrupted-private-ref", 0)]
    [Arguments("interrupted-detached-commit", 0)]
    [Arguments("interrupted-unreadable-index", 0)]
    [Arguments("interrupted-files-without-git", 0)]
    [Arguments("interrupted-other-repository", 0)]
    [Arguments("interrupted-other-worktree", 0)]
    [Arguments("interrupted-no-head-with-files", 0)]
    [Arguments("interrupted-moved-branch", 0)]
    [Arguments("interrupted-unlocked-without-index", 0)]
    [Arguments("interrupted-held-elsewhere", 0)]
    [Arguments("interrupted-registered-twice", 0)]
    public async Task C0695_the_advised_commands_lead_to_a_prepared_task(string scenario, int choice)
    {
        using var repo = new ScratchGitRepo("c0695-wayout");
        var (service, first, head) = await PreparedAsync(repo);
        await ArrangeAsync(scenario, repo, first, RetryOf(repo, first), head);
        var commits = (await repo.GitReadAsync("rev-list", "--all")).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var advice = new List<string>();

        AgentTask retry;
        while (true)
        {
            retry = RetryOf(repo, first);
            if (scenario.Contains("other-start")) retry.WorktreeBaseRequestedRef = (await repo.GitReadAsync("rev-parse", "HEAD")).Trim();
            try
            {
                await service.CreateForTaskAsync(retry, CancellationToken.None);
                break;
            }
            catch (ConflictException refused)
            {
                advice.Add(refused.Message);
                advice.Count.ShouldBeLessThan(3, "the way out does not end: " + string.Join("\n---\n", advice));
                var ways = refused.Message.Split("then retry the task").Select(CommandsIn).Where(way => way.Length > 0).ToArray();
                ways.ShouldNotBeEmpty(refused.Message);
                foreach (var command in ways[Math.Min(choice, ways.Length - 1)])
                    await RunAdvisedAsync(command);
            }
        }

        advice.ShouldNotBeEmpty("the scenario is a refusal");
        var context = string.Join("\n---\n", advice);
        var real = (await RequiredGitAsync(retry.WorktreePath!, "symbolic-ref", "HEAD")).Trim();
        real.ShouldBe("refs/heads/" + retry.WorktreeBranch, context);
        retry.WorktreeBranch.ShouldBe(first.WorktreeBranch, context);
        File.Exists(Path.Combine(retry.WorktreePath!, "README.md")).ShouldBeTrue(context);
        (await RequiredGitAsync(retry.WorktreePath!, "status", "--porcelain")).ShouldBeEmpty(context);
        if (retry.WorktreeBaseSha is { } start)
        {
            var from = scenario.Contains("other-start") && choice == 1 ? retry.WorktreeBaseRequestedRef : head;
            start.ShouldBe(from, context);
            (await RequiredGitAsync(retry.WorktreePath!, "merge-base", start, "HEAD")).Trim().ShouldBe(start, context);
        }
        var reachable = (await repo.GitReadAsync("rev-list", "--all")).Split('\n').ToHashSet();
        commits.Where(commit => !reachable.Contains(commit)).ShouldBeEmpty("no commit is lost: " + context);
        if (scenario.StartsWith("interrupted-other-", StringComparison.Ordinal) && !scenario.Contains("start"))
            Directory.EnumerateFiles(repo.WorktreeRoot, "mine.md", SearchOption.AllDirectories).Count().ShouldBe(1, context);
    }

    private static string[] CommandsIn(string text) => text.Split('\n')
        .Where(line => line.StartsWith("git ", StringComparison.Ordinal) || line.StartsWith("mv ", StringComparison.Ordinal)).ToArray();

    private static async Task RunAdvisedAsync(string command)
    {
        command.ShouldNotContain(" and ");
        var words = new List<string>();
        foreach (System.Text.RegularExpressions.Match word in System.Text.RegularExpressions.Regex.Matches(command, "(?:\"[^\"]*\"|[^ \"])+"))
            words.Add(word.Value.Replace("\"", ""));
        if (words[0] == "git")
        {
            var ran = await ScratchGitRepo.GitInAsync(Path.GetTempPath(), words.Skip(1).ToArray());
            ran.Ok.ShouldBeTrue($"{command}: {ran.StdErr}");
            return;
        }
        words.Count.ShouldBe(3, command);
        Path.Exists(words[2]).ShouldBeFalse(command);
        if (File.Exists(words[1])) File.Move(words[1], words[2]);
        else Directory.Move(words[1], words[2]);
    }

    // The folder is looked at once more after its rename: what was put there in between is given back.
    [Test]
    public async Task C0695_a_folder_swapped_before_its_removal_is_given_back()
    {
        using var repo = new ScratchGitRepo("c0695-swap");
        var (_, first, _) = await PreparedAsync(repo);
        var path = first.WorktreePath!;
        InterruptedWorktreeCreation.Simulate(repo.WorktreeRoot, path);

        var refused = await Should.ThrowAsync<ConflictException>(() => ServiceWith(repo, renames: WorktreeRenames.System with
        {
            MoveDirectory = (source, destination) =>
            {
                if (source == path)
                {
                    DeleteTree(source);
                    Directory.CreateDirectory(Path.Combine(source, ".git"));
                    File.WriteAllText(Path.Combine(source, "mine.md"), "mine");
                }
                Directory.Move(source, destination);
            },
        }).CreateForTaskAsync(RetryOf(repo, first), CancellationToken.None));

        refused.Message.ShouldContain("is not this creation's .git file");
        refused.Message.ShouldContain("nothing removed");
        File.ReadAllText(Path.Combine(path, "mine.md")).ShouldBe("mine");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task C0695_a_foreign_folder_under_the_private_name_is_never_deleted(bool rebuild)
    {
        using var repo = new ScratchGitRepo("c0695-aside");
        var (service, first, _) = await PreparedAsync(repo);
        var path = first.WorktreePath!;
        string? aside = null;
        void Arrange()
        {
            InterruptedWorktreeCreation.Simulate(repo.WorktreeRoot, path);
        }
        Arrange();
        await Should.ThrowAsync<OperationCanceledException>(() => ServiceWith(repo, renames: WorktreeRenames.System with
        {
            MoveDirectory = (_, destination) => { aside = destination; throw new OperationCanceledException(); },
        }).CreateForTaskAsync(RetryOf(repo, first), CancellationToken.None));
        await service.CreateForTaskAsync(RetryOf(repo, first), CancellationToken.None);
        if (rebuild) DeleteTree(path);
        else Arrange();
        Directory.CreateDirectory(aside.ShouldNotBeNull());
        await File.WriteAllTextAsync(Path.Combine(aside, "mine.md"), "mine");

        var refused = await Should.ThrowAsync<ConflictException>(
            () => service.CreateForTaskAsync(RetryOf(repo, first), CancellationToken.None));

        refused.Message.ShouldContain("nothing removed");
        File.ReadAllText(Path.Combine(aside, "mine.md")).ShouldBe("mine");
        foreach (var command in CommandsIn(refused.Message)) await RunAdvisedAsync(command);
        await service.CreateForTaskAsync(RetryOf(repo, first), CancellationToken.None);
        Directory.EnumerateFiles(repo.WorktreeRoot, "mine.md", SearchOption.AllDirectories).Count().ShouldBe(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C0695_a_long_history_in_the_registration_still_gives_a_refusal(bool unreadable)
    {
        using var repo = new ScratchGitRepo("c0695-long");
        var (service, first, head) = await PreparedAsync(repo);
        var admin = InterruptedWorktreeCreation.AdminDirectory(first.WorktreePath!);
        var older = (await repo.GitReadAsync("commit-tree", "HEAD^{tree}", "-p", head, "-m", "older")).Trim();
        var only = (await repo.GitReadAsync("commit-tree", "HEAD^{tree}", "-p", older, "-m", "only here")).Trim();
        // Keep the commits at the end of a long log. Even after deduplication, 1,024 IDs need
        // over 40,000 characters on Windows (limit 32,767). Looking up 30,000 missing objects
        // can exhaust the 30 s git budget before rev-list reaches the two real commits.
        var distinctIds = OperatingSystem.IsWindows() ? 1024 : 30000;
        await File.AppendAllTextAsync(Path.Combine(admin, "logs", "HEAD"), string.Concat(Enumerable.Range(1, 30000)
            .Select(i => ((i - 1) % distinctIds + 1).ToString("x40")).Append(older).Append(only)
            .Select(id => new string('0', 40) + " " + id + " a <a@a> 1 +0000\tx\n")));
        await repo.GitAsync("worktree", "lock", "--reason", "operator hold", first.WorktreePath!);
        DeleteTree(first.WorktreePath!);
        if (unreadable)
        {
            var file = Path.Combine(repo.Path, ".git", "objects", older[..2], older[2..]);
            File.SetAttributes(file, FileAttributes.Normal);
            File.Delete(file);
        }

        var refused = await Should.ThrowAsync<ConflictException>(
            () => service.CreateForTaskAsync(RetryOf(repo, first), CancellationToken.None));

        refused.Message.ShouldContain("is locked (operator hold)");
        refused.Message.ShouldContain("then retry the task");
        var named = CommandsIn(refused.Message).Where(command => command.StartsWith("git ", StringComparison.Ordinal)).ToArray();
        if (unreadable) named.ShouldBeEmpty();
        else named.ShouldHaveSingleItem().ShouldEndWith(only, customMessage: "one branch keeps both commits");
    }

    [Test]
    [Arguments("published")]
    [Arguments("attached-before")]
    public async Task C0695_a_branch_at_its_start_that_may_be_in_use_is_not_made_again(string reason)
    {
        using var repo = new ScratchGitRepo("c0695-in-use");
        var (service, first, head) = await PreparedAsync(repo);
        if (reason == "published")
        {
            await repo.GitAsync("update-ref", "refs/remotes/origin/" + first.WorktreeBranch, head);
        }
        else
        {
            InterruptedWorktreeCreation.LoseRegistrationAndDirectory(first.WorktreePath!);
            await service.CreateForTaskAsync(RetryOf(repo, first), CancellationToken.None);
        }
        InterruptedWorktreeCreation.DiedBeforeRegistration(repo.WorktreeRoot, first.WorktreePath!);
        await repo.CommitFileAsync("later.md", "later\n");
        var retry = RetryOf(repo, first);
        retry.WorktreeBaseRequestedRef = (await repo.GitReadAsync("rev-parse", "HEAD")).Trim();

        (await Should.ThrowAsync<ConflictException>(() => service.CreateForTaskAsync(retry, CancellationToken.None)))
            .Message.ShouldContain("must start at");
        (await repo.GitReadAsync("rev-parse", "refs/heads/" + first.WorktreeBranch)).Trim().ShouldBe(head);
    }

    [Test]
    [Arguments("never-got-further")]
    [Arguments("not-locked")]
    [Arguments("operator-lock")]
    [Arguments("has-head")]
    [Arguments("has-index")]
    public async Task C0695_an_empty_commondir_is_finished_only_for_an_add_that_never_got_further(string fact)
    {
        using var repo = new ScratchGitRepo("c0695-commondir");
        var (_, first, _) = await PreparedAsync(repo);
        var (_, manager) = CreateService(repo);
        var admin = InterruptedWorktreeCreation.Simulate(repo.WorktreeRoot, first.WorktreePath!);
        if (fact == "not-locked") File.Delete(Path.Combine(admin, "locked"));
        if (fact == "operator-lock") await File.WriteAllTextAsync(Path.Combine(admin, "locked"), "operator hold");
        if (fact != "has-head") File.Delete(Path.Combine(admin, "HEAD"));
        if (fact != "has-index") File.Delete(Path.Combine(admin, "index"));
        await File.WriteAllTextAsync(Path.Combine(admin, "commondir"), "");

        (await manager.FinishCommondirAsync(repo.Path, CancellationToken.None)).ShouldBe(fact == "never-got-further");

        (await File.ReadAllTextAsync(Path.Combine(admin, "commondir"))).ShouldBe(fact == "never-got-further" ? "../..\n" : "");
    }

    [Test]
    public async Task C0695_an_empty_commondir_that_cannot_be_written_is_a_refusal()
    {
        using var repo = new ScratchGitRepo("c0695-commondir-ro");
        var (service, first, _) = await PreparedAsync(repo);
        var admin = InterruptedWorktreeCreation.Simulate(repo.WorktreeRoot, first.WorktreePath!);
        File.Delete(Path.Combine(admin, "HEAD"));
        File.Delete(Path.Combine(admin, "index"));
        var commondir = Path.Combine(admin, "commondir");
        await File.WriteAllTextAsync(commondir, "");
        File.SetAttributes(commondir, FileAttributes.ReadOnly);
        try
        {
            File.Open(commondir, FileMode.Open, FileAccess.Write).Dispose();
            return; // The superuser writes read-only files.
        }
        catch (UnauthorizedAccessException) { }

        var refused = await Should.ThrowAsync<ConflictException>(
            () => service.CreateForTaskAsync(RetryOf(repo, first), CancellationToken.None));
        refused.Message.ShouldContain("nothing removed");
        refused.Message.ShouldContain("then retry the task");

        File.SetAttributes(commondir, FileAttributes.Normal);
        await service.CreateForTaskAsync(RetryOf(repo, first), CancellationToken.None);
    }

    [Test]
    public async Task C0695_git_wins_over_a_record_that_names_another_branch()
    {
        using var repo = new ScratchGitRepo("c0695-record-branch");
        var (service, first, head) = await PreparedAsync(repo);
        await ArrangeAsync("record-of-another-branch", repo, first, RetryOf(repo, first), head);
        await repo.GitAsync("worktree", "add", first.WorktreePath!, first.WorktreeBranch!);

        var retry = RetryOf(repo, first);
        await service.CreateForTaskAsync(retry, CancellationToken.None);

        retry.WorktreeBranch.ShouldBe(first.WorktreeBranch);
        retry.WorktreeBaseSha.ShouldBeNull();
    }

    [Test]
    public async Task C0695_a_checkout_added_by_hand_from_another_start_has_an_unknown_base()
    {
        using var repo = new ScratchGitRepo("c0695-hand");
        var (service, first, head) = await PreparedAsync(repo);
        await ArrangeAsync("interrupted-other-start-with-commits", repo, first, RetryOf(repo, first), head);
        await repo.GitAsync("worktree", "add", first.WorktreePath!, first.WorktreeBranch!);

        var retry = RetryOf(repo, first);
        retry.WorktreeBaseRequestedRef = (await repo.GitReadAsync("rev-parse", "HEAD")).Trim();
        await service.CreateForTaskAsync(retry, CancellationToken.None);

        retry.WorktreePath.ShouldBe(first.WorktreePath);
        retry.WorktreeBaseSha.ShouldBeNull();
        retry.WorktreeBaseRef.ShouldBeNull();
    }

    [Test]
    [Arguments(2)]
    [Arguments(int.MaxValue)]
    public async Task C0695_the_rebuild_waits_for_a_program_that_holds_the_folder(int refusals)
    {
        using var repo = new ScratchGitRepo("c0695-held");
        var (_, first, head) = await PreparedAsync(repo);
        var admin = InterruptedWorktreeCreation.AdminDirectory(first.WorktreePath!);
        await File.WriteAllTextAsync(Path.Combine(first.WorktreePath!, "staged.md"), "staged\n");
        await RequiredGitAsync(first.WorktreePath!, "add", "staged.md");
        DeleteTree(first.WorktreePath!);
        var calls = 0;
        var service = ServiceWith(repo, renames: WorktreeRenames.System with
        {
            Windows = true, Pause = _ => { },
            MoveDirectory = (source, destination) =>
            {
                if (calls++ < refusals) throw new IOException("in use") { HResult = unchecked((int)0x80070020) };
                Directory.Move(source, destination);
            },
        });

        var retry = RetryOf(repo, first);
        if (refusals == int.MaxValue)
        {
            var refused = await Should.ThrowAsync<ConflictException>(() => service.CreateForTaskAsync(retry, CancellationToken.None));
            refused.Message.ShouldContain("retry the task first");
            refused.Message.ShouldContain("nothing removed");
            calls.ShouldBe(WorktreeRenames.SharingAttempts);
            File.Exists(Path.Combine(admin, "index")).ShouldBeTrue("staged-work-kept");
            return;
        }
        await service.CreateForTaskAsync(retry, CancellationToken.None);
        retry.WorktreeBaseSha.ShouldBe(head);
        (await RequiredGitAsync(retry.WorktreePath!, "status", "--porcelain")).ShouldBe("A  staged.md\n", "staged-work-kept");
    }

    [Test]
    public async Task C0695_a_rebuild_that_times_out_is_a_refusal_to_retry()
    {
        using var repo = new ScratchGitRepo("c0695-timeout");
        await repo.CommitFileAsync(".gitattributes", "*.md filter=slow\n");
        var (_, first, _) = await PreparedAsync(repo);
        DeleteTree(first.WorktreePath!);
        using var hold = ShellHold.Create();
        await repo.GitAsync("config", "filter.slow.smudge", hold.ReadCommand);

        var retry = RetryOf(repo, first);
        var refused = await Should.ThrowAsync<ConflictException>(
            () => ServiceWith(repo, addTimeoutSeconds: 1).CreateForTaskAsync(retry, CancellationToken.None));
        refused.Message.ShouldContain("could not be restored from its registration");
        refused.Message.ShouldContain("retry the task first");
    }

    [Test]
    public async Task C0695_a_rebuild_does_not_reuse_an_older_unfinished_copy()
    {
        using var repo = new ScratchGitRepo("c0695-stale-copy");
        var (_, first, _) = await PreparedAsync(repo);
        var admin = InterruptedWorktreeCreation.AdminDirectory(first.WorktreePath!);
        DeleteTree(first.WorktreePath!);
        string? copy = null;
        await Should.ThrowAsync<ConflictException>(() => ServiceWith(repo, renames: WorktreeRenames.System with
        {
            MoveDirectory = (source, _) => { copy = source; throw new IOException("stopped"); },
        }).CreateForTaskAsync(RetryOf(repo, first), CancellationToken.None));
        Directory.CreateDirectory(copy.ShouldNotBeNull());
        await File.WriteAllTextAsync(Path.Combine(copy, ".git"), "gitdir: " + admin + "\n");
        await File.WriteAllTextAsync(Path.Combine(copy, "left-over.md"), "from the earlier attempt");

        var retry = RetryOf(repo, first);
        await ServiceWith(repo).CreateForTaskAsync(retry, CancellationToken.None);

        (await RequiredGitAsync(retry.WorktreePath!, "status", "--porcelain")).ShouldBeEmpty("clean-checkout");
        Directory.Exists(copy).ShouldBeFalse();
    }

    [Test]
    public async Task C0695_a_card_spawn_never_attaches_an_existing_branch()
    {
        using var repo = new ScratchGitRepo("c0695-spawn");
        var (_, first, _) = await PreparedAsync(repo);
        InterruptedWorktreeCreation.LoseRegistrationAndDirectory(first.WorktreePath!);
        var (_, manager) = CreateService(repo);
        var before = await SnapshotAsync(repo, first.WorktreePath!);

        var refused = await Should.ThrowAsync<ConflictException>(
            () => manager.CreateAsync(repo.Path, Path.GetFileName(first.WorktreePath!)["card-".Length..], "master", CancellationToken.None));

        refused.Message.ShouldBe("Worktree branch already exists: " + first.WorktreeBranch);
        (await SnapshotAsync(repo, first.WorktreePath!)).ShouldBe(before);
    }

    [Test]
    public async Task C0695_a_failed_branch_read_still_asks_for_another_owner()
    {
        using var repo = new ScratchGitRepo("c0695-owner-unread");
        var (_, first, _) = await PreparedAsync(repo);
        InterruptedWorktreeCreation.LoseRegistrationAndDirectory(first.WorktreePath!);
        var store = new BranchOwnerStore { Other = Guid.NewGuid() };

        var refused = await Should.ThrowAsync<ConflictException>(() => ServiceWith(repo, store, git: new UnreadableBranchGit())
            .CreateForTaskAsync(RetryOf(repo, first), CancellationToken.None));

        refused.Message.ShouldContain($"belongs to task {store.Other:N}");
    }

    private sealed class UnreadableBranchGit : LandingGit
    {
        public override Task<LandingGitResult> RunAsync(string repository, IReadOnlyList<string> arguments, CancellationToken ct) =>
            arguments[0] == "show-ref"
                ? base.RunAsync(repository, ["show-ref", "--no-such-option"], ct)
                : base.RunAsync(repository, arguments, ct);
    }

    private static DelegationWorktreeService ServiceWith(ScratchGitRepo repo, IDelegationWorktreeStore? store = null,
        WorktreeRenames? renames = null, int addTimeoutSeconds = 180, LandingGit? git = null)
    {
        var settings = Options.Create(new GitSettings
        {
            WorktreeBasePath = repo.WorktreeRoot, WorktreeAddTimeoutSeconds = addTimeoutSeconds, DefaultBranch = "master",
        });
        git ??= new LandingGit();
        var leases = new RepositoryMutationLease(git);
        var manager = new WorktreeManager(settings, TimeProvider.System, NullLogger<WorktreeManager>.Instance, null, leases, git)
        {
            Renames = renames ?? WorktreeRenames.System,
        };
        return new DelegationWorktreeService(manager,
            new GitService(NullLogger<GitService>.Instance), NullLogger<DelegationWorktreeService>.Instance,
            new GitWorkspaceService(NullLogger<GitWorkspaceService>.Instance), leases, git, gitSettings: settings, store: store);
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

        if (Environment.UserName == "root") Skip.Test("root reads a mode-000 directory");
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
        var store = new BranchOwnerStore { Other = Guid.NewGuid() };
        var service = ServiceWith(repo, store);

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
            case "rewritten-interrupted-branch":
                InterruptedWorktreeCreation.DiedBeforeRegistration(repo.WorktreeRoot, path);
                await repo.GitAsync("update-ref", refName,
                    (await repo.GitReadAsync("commit-tree", tree, "-m", "unrelated")).Trim());
                break;
            case "rewritten-published-branch":
                await repo.GitAsync("update-ref", "refs/remotes/origin/" + first.WorktreeBranch, head);
                goto case "rewritten-interrupted-branch";
            case "registered-rewritten-interrupted-branch":
                InterruptedWorktreeCreation.DiedBeforeFinalSave(repo.WorktreeRoot, path);
                DeleteTree(path);
                await repo.GitAsync("update-ref", refName,
                    (await repo.GitReadAsync("commit-tree", tree, "-m", "unrelated")).Trim());
                break;
            case "registered-unreadable-index":
                DeleteTree(path);
                await File.WriteAllTextAsync(Path.Combine(admin, "index"), "not an index");
                break;
            case "interrupted-other-start-with-commits":
                await CommitWorkAsync(path);
                InterruptedWorktreeCreation.DiedBeforeRegistration(repo.WorktreeRoot, path);
                await repo.CommitFileAsync("later.md", "later\n");
                retry.WorktreeBaseRequestedRef = (await repo.GitReadAsync("rev-parse", "HEAD")).Trim();
                break;
            case "moved-folder":
                // Outside the managed root: a checkout under it is adopted by the listing instead.
                await repo.GitAsync("worktree", "move", path, Path.Combine(repo.Path, ".git", "moved"));
                break;
            case "moved-folder-elsewhere":
                await RequiredGitAsync(path, "checkout", "--detach");
                goto case "moved-folder";
            case "folder-with-files":
                InterruptedWorktreeCreation.LoseRegistrationAndDirectory(path);
                Directory.CreateDirectory(path);
                await File.WriteAllTextAsync(Path.Combine(path, "notes.md"), "someone's file");
                break;
            case "interrupted-files-without-git":
                InterruptedWorktreeCreation.Simulate(repo.WorktreeRoot, path);
                File.Delete(Path.Combine(path, ".git"));
                await File.WriteAllTextAsync(Path.Combine(path, "README.md"), "base\n");
                break;
            case "interrupted-other-repository":
                InterruptedWorktreeCreation.Simulate(repo.WorktreeRoot, path);
                DeleteTree(path);
                Directory.CreateDirectory(path);
                await RequiredGitAsync(path, "init", "-q", "-b", "mine");
                await RequiredGitAsync(path, "config", "user.name", "a");
                await RequiredGitAsync(path, "config", "user.email", "a@a");
                await CommitWorkAsync(path, "mine.md");
                break;
            case "interrupted-other-worktree":
                InterruptedWorktreeCreation.Simulate(repo.WorktreeRoot, path);
                DeleteTree(path);
                var elsewhere = Path.Combine(repo.Path, ".git", "elsewhere");
                await repo.GitAsync("worktree", "add", "-b", "other", elsewhere);
                await File.WriteAllTextAsync(Path.Combine(elsewhere, "mine.md"), "uncommitted");
                Directory.Move(elsewhere, path);
                break;
            case "interrupted-folder-is-a-link":
                InterruptedWorktreeCreation.Simulate(repo.WorktreeRoot, path);
                Directory.Move(path, path + ".real");
                if (OperatingSystem.IsWindows()) DirectoryLink.TryCreate(path, path + ".real").ShouldNotBeNull();
                else Directory.CreateSymbolicLink(path, path + ".real");
                break;
            case "interrupted-no-head-with-files":
                InterruptedWorktreeCreation.Simulate(repo.WorktreeRoot, path);
                File.Delete(Path.Combine(admin, "HEAD"));
                File.Delete(Path.Combine(admin, "index"));
                await File.WriteAllTextAsync(Path.Combine(path, "notes.md"), "someone's file");
                break;
            case "interrupted-moved-branch":
                InterruptedWorktreeCreation.Simulate(repo.WorktreeRoot, path);
                await repo.GitAsync("update-ref", refName,
                    (await repo.GitReadAsync("commit-tree", tree, "-p", head, "-m", "moved")).Trim());
                break;
            case "interrupted-unlocked-without-index":
                InterruptedWorktreeCreation.DiedBeforeFinalSave(repo.WorktreeRoot, path);
                File.Delete(Path.Combine(admin, "index"));
                break;
            case "interrupted-held-elsewhere":
                InterruptedWorktreeCreation.Simulate(repo.WorktreeRoot, path);
                await repo.GitAsync("worktree", "add", "--force", Path.Combine(repo.Path, ".git", "elsewhere"), first.WorktreeBranch!);
                break;
            case "interrupted-registered-twice":
                InterruptedWorktreeCreation.Simulate(repo.WorktreeRoot, path);
                Directory.CreateDirectory(admin + "1");
                foreach (var name in new[] { "gitdir", "commondir", "HEAD", "locked" })
                    File.Copy(Path.Combine(admin, name), Path.Combine(admin + "1", name));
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
            case "branch-lock":
                InterruptedWorktreeCreation.DiedBeforeRegistration(repo.WorktreeRoot, path);
                await File.WriteAllTextAsync(Path.Combine(repo.Path, ".git", refName + ".lock"), "");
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
        if (Directory.Exists(worktreePath))
            foreach (var file in Directory.EnumerateFiles(worktreePath, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
                text.AppendLine(file + " " + new FileInfo(file).Length);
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
