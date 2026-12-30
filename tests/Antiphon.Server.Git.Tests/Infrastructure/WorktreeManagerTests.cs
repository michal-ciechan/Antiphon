using System.Diagnostics;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.TestSupport;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;
using TUnit.Core.Exceptions;

namespace Antiphon.Tests.Infrastructure;

[Category("Unit")]
public class WorktreeManagerTests
{
    [Test]
    [Arguments("", false, false)]
    [Arguments(" M tracked.txt\0", true, false)]
    [Arguments("?? new.txt\0", false, true)]
    [Arguments("!! bin-private/data.txt\0", false, true)]
    [Arguments("R  new.txt\0old.txt\0?? new.bin\0", true, true)]
    [Arguments("malformed\0", true, true)]
    public void Residue_status_distinguishes_clean_tracked_and_protected_files(string status, bool tracked, bool untracked)
    {
        WorktreeManager.ParsePorcelainDirtiness(status).ShouldBe((tracked, untracked));
    }

    [Test]
    public void ParseWorktreeList_captures_locked_reason_and_prunable_reason()
    {
        const string porcelain = """
            worktree /repo
            HEAD abcdef
            branch refs/heads/master

            worktree /trees/card-task-1
            HEAD 111
            branch refs/heads/feat/card-task-1
            locked initializing

            worktree /trees/card-task-2
            HEAD 222
            branch refs/heads/feat/card-task-2
            prunable gitdir file points to non-existent location

            """;

        var entries = WorktreeManager.ParseWorktreeList(porcelain);
        entries.Count.ShouldBe(3);

        var locked = entries.Single(e => e.Path == "/trees/card-task-1");
        locked.Locked.ShouldBeTrue();
        locked.LockReason.ShouldBe("initializing");
        locked.Prunable.ShouldBeFalse();

        var prunable = entries.Single(e => e.Path == "/trees/card-task-2");
        prunable.Prunable.ShouldBeTrue();
        prunable.PrunableReason.ShouldBe("gitdir file points to non-existent location");
        prunable.Locked.ShouldBeFalse();
    }

    [Test]
    public void TryParseDelegateTaskBranch_accepts_feat_card_task_short_ids_only()
    {
        WorktreeManager.TryParseDelegateTaskBranch("feat/card-task-aabbccdd", out var shortId)
            .ShouldBeTrue();
        shortId.ShouldBe("aabbccdd");
        WorktreeManager.TryParseDelegateTaskBranch("refs/heads/feat/card-task-AABBCCDD", out shortId)
            .ShouldBeTrue();
        shortId.ShouldBe("aabbccdd");
        WorktreeManager.TryParseDelegateTaskBranch("feat/card-E03-003", out _).ShouldBeFalse();
        WorktreeManager.TryParseDelegateTaskBranch("feat/card-task-nothexxx", out _).ShouldBeFalse();
        WorktreeManager.TryParseDelegateTaskBranch("feat/card-task-short", out _).ShouldBeFalse();
        WorktreeManager.TryParseDelegateTaskBranch(null, out _).ShouldBeFalse();
    }

    [Test]
    public void ParseWorktreeList_captures_a_bare_locked_line()
    {
        const string porcelain = """
            worktree /trees/card-task-3
            HEAD 333
            branch refs/heads/feat/card-task-3
            locked

            """;

        var entries = WorktreeManager.ParseWorktreeList(porcelain);
        entries.ShouldHaveSingleItem();
        entries[0].Locked.ShouldBeTrue();
        entries[0].LockReason.ShouldBe("");
        entries[0].Prunable.ShouldBeFalse();
    }

    [Test]
    public void IsAlreadyUnregisteredWorktreeError_matches_only_the_not_a_working_tree_fatal()
    {
        WorktreeManager.IsAlreadyUnregisteredWorktreeError(
            "fatal: 'C:\\trees\\card-x' is not a working tree\n").ShouldBeTrue();
        WorktreeManager.IsAlreadyUnregisteredWorktreeError(
            "fatal: 'C:/trees/card-x' is not a working tree").ShouldBeTrue();
        WorktreeManager.IsAlreadyUnregisteredWorktreeError(
            "fatal: cannot remove a locked working tree;\nuse 'remove -f -f' to override or unlock first\n")
            .ShouldBeFalse();
        WorktreeManager.IsAlreadyUnregisteredWorktreeError(
            "fatal: validation failed, cannot remove working tree: 'C:\\trees\\card-x/.git' does not exist\n")
            .ShouldBeFalse();
        WorktreeManager.IsAlreadyUnregisteredWorktreeError(
            "error: failed to delete '...': Permission denied\n").ShouldBeFalse();
        WorktreeManager.IsAlreadyUnregisteredWorktreeError("").ShouldBeFalse();
    }

    [Test]
    public void C1502_ForwardSlashDriveLetterGitPathIsOsCanonical()
    {
        // Git for Windows prints C:/... . The stored GitDirectory is compared with Path.GetFullPath.
        const string git = "C:/Users/lndco/AppData/Local/Temp/antiphon-worktree-tests/repo/.git/worktrees/card-task-deadbeef";
        var canonical = WorktreeManager.CanonicalGitPath(git);
        canonical.ShouldBe(Path.GetFullPath(git));
        canonical.ShouldNotBe(git);
    }
}

[Category("Unit")]
public class WorktreeManagerSafetyTests
{
    [Test]
    public void Sanitise_rejects_path_traversal_and_special_chars()
    {
        foreach (var cardId in new[] { "../x", "x/../y", "x;y", "x y", "x\\y", "x/y", "x\0y", "#3" })
        {
            Should.Throw<ValidationException>(() => WorktreeManager.ValidateCardId(cardId));
        }
    }

    [Test]
    public void Sanitise_accepts_safe_identifier_and_builds_expected_names()
    {
        WorktreeManager.ValidateCardId("E03_001-alpha.2").ShouldBe("E03_001-alpha.2");
        WorktreeManager.BuildDirectoryName("E03_001-alpha.2").ShouldBe("card-E03_001-alpha.2");
        WorktreeManager.BuildBranchName("E03_001-alpha.2").ShouldBe("feat/card-E03_001-alpha.2");
    }

    [Test]
    public void Worktree_path_confinement_rejects_resolved_escape()
    {
        var root = Path.Combine(Path.GetTempPath(), $"antiphon-root-{Guid.NewGuid():N}");
        var underRoot = Path.Combine(root, "card-E03");
        var escaped = Path.Combine(root, "..", $"antiphon-escape-{Guid.NewGuid():N}");

        WorktreeManager.IsPathUnderRoot(underRoot, root).ShouldBeTrue();
        WorktreeManager.IsPathUnderRoot(escaped, root).ShouldBeFalse();
    }
}

[Category("GitIntegration")]
[Category("Integration")]
// CARD-1421 git lane: every child here, the manager's and the fixture's, is git in a repository the fixture owns.
// The tests whose git runs a non-git child (a smudge filter through the shell, a push into a local bare remote,
// which runs git-receive-pack through `sh -c`) are WorktreeManagerFilterChildTests.
[ParallelLimiter<Antiphon.Tests.TestHelpers.GitProcessSpawnLimit>]
[Category("Slow")]
public class WorktreeManagerGitIntegrationTests
{
    [Test]
    public void Windows_registration_assertions_use_git_separators()
    {
        const string native = @"C:\fixture\worktrees\card-task-aabbccdd";
        const string porcelain = "worktree C:/fixture/worktrees/card-task-aabbccdd\nHEAD abc\nbranch refs/heads/feat/card-task-aabbccdd\n\n";
        porcelain.ShouldContain(RegistrationLine(native));
        porcelain.ShouldNotContain(RegistrationLine(@"C:\fixture\worktrees\card-task-deadbeef"));
    }

    private static string RegistrationLine(string path) => "worktree " + path.Replace('\\', '/');

    [Test]
    public async Task C1213_ExplicitBranchKeepsDirectoryIdentity()
    {
        // case -> mutation -> red: new branch; ignore explicit branch -> symbolic-head differs.
        foreach (var branch in new[] { "feat/card-task-deadbeef", "feat/card-1213-code-deadbeef" })
        {
            using var env = await GitTestEnvironment.CreateAsync();
            var manager = BuildManager(env.WorktreeRoot);
            var method = typeof(WorktreeManager).GetMethod("CreateAsync", [typeof(string), typeof(string), typeof(string), typeof(string), typeof(CancellationToken)])
                .ShouldNotBeNull("explicit branch creation API");
            var info = await (Task<Antiphon.Server.Application.Dtos.WorktreeInfo>)method.Invoke(manager, [env.RepoPath, "task-deadbeef", "HEAD", branch, CancellationToken.None])!;
            (await GitTestEnvironment.RunGitAsync(info.Path, "symbolic-ref", "HEAD")).Trim().ShouldBe("refs/heads/" + branch, "symbolic-head");
            info.Path.ShouldBe(Path.Combine(env.WorktreeRoot, "card-task-deadbeef"), "directory-identity");
            info.CardId.ShouldBe("task-deadbeef", "metadata-identity");
            (await manager.ListAsync(env.RepoPath, default)).Single().Branch.ShouldBe(branch);
        }
    }
    [Test]
    public async Task C1213_ScanBothFormsAndExcludeCardSpawn()
    {
        // restore legacy-only glob -> dangling-set loses modern ref; bypass parser -> canary included.
        using var env = await GitTestEnvironment.CreateAsync();
        var branches = new[] { "feat/card-task-deadbeef", "feat/card-1213-code-cafebabe", "feat/card-task-aabbccdd", "feat/card-1213-review-11223344", "feat/card-1213", "feat/card-E03-003", "feat/card-1213-Code-12345678" };
        foreach (var branch in branches) await GitTestEnvironment.RunGitAsync(env.RepoPath, "branch", branch);
        foreach (var branch in branches.Skip(2))
            await GitTestEnvironment.RunGitAsync(env.RepoPath, "worktree", "add", Path.Combine(env.WorktreeRoot, "card-task-" + branch.Split('-').Last()), branch);
        var scan = await BuildManager(env.WorktreeRoot).ScanDelegateWorktreesAsync(env.RepoPath, default);
        scan.Select(x => x.Branch).Order().ShouldBe(branches.Take(4).Order(), "scan-excludes-canary");
        scan.Where(x => !x.Registered).Select(x => x.Branch).Order().ShouldBe(branches.Take(2).Order(), "dangling-set");
        scan.Select(x => x.ShortId).Order().ShouldBe(new[] { "deadbeef", "cafebabe", "aabbccdd", "11223344" }.Order());
    }

    [Test]
    public async Task C2137_Create_recognizes_and_preserves_a_branch_made_after_a_cached_miss()
    {
        using var env = await GitTestEnvironment.CreateAsync();
        var manager = BuildManager(env.WorktreeRoot, new FakeTimeProvider());
        var root = Directory.CreateDirectory(Path.Combine(env.TempRoot, "new-repository")).FullName;
        var child = Directory.CreateDirectory(Path.Combine(root, "child")).FullName;
        const string branch = "feat/card-task-deadbeef";
        (await manager.ScanDelegateWorktreesAsync(child, default)).ShouldBeEmpty();

        await GitTestEnvironment.RunGitAsync(root, "init", "-b", "main");
        await GitTestEnvironment.RunGitAsync(root, "-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
            "commit", "--allow-empty", "-m", "seed");
        await GitTestEnvironment.RunGitAsync(root, "branch", branch);
        var before = (await GitTestEnvironment.RunGitAsync(root, "rev-parse", branch)).Trim();

        var conflict = await Should.ThrowAsync<ConflictException>(
            () => manager.CreateAsync(child, "task-deadbeef", "HEAD", default));
        conflict.Message.ShouldContain("Worktree branch already exists");
        (await GitTestEnvironment.RunGitAsync(root, "rev-parse", branch)).Trim().ShouldBe(before);
        Directory.Exists(Path.Combine(env.WorktreeRoot, "card-task-deadbeef")).ShouldBeFalse();
        Directory.EnumerateFiles(env.WorktreeRoot, "*.json", SearchOption.AllDirectories)
            .ShouldBeEmpty("the branch conflict precedes a creation intent");
    }

    [Test]
    public async Task C2137_Interrupted_creation_reads_the_restored_registration_despite_a_cached_miss()
    {
        using var env = await GitTestEnvironment.CreateAsync();
        var manager = BuildManager(env.WorktreeRoot, new FakeTimeProvider());
        var child = Directory.CreateDirectory(Path.Combine(env.RepoPath, "child")).FullName;
        var worktree = await manager.CreateAsync(child, "task-deadbeef", "HEAD", default);
        InterruptedWorktreeCreation.Simulate(env.WorktreeRoot, worktree.Path);
        var gitDirectory = Path.Combine(env.RepoPath, ".git");
        var parked = Path.Combine(env.TempRoot, "parked-git");
        Directory.Move(gitDirectory, parked);
        try { (await manager.ScanDelegateWorktreesAsync(child, default)).ShouldBeEmpty(); }
        finally { Directory.Move(parked, gitDirectory); }

        var recreated = await manager.CreateAsync(child, "task-deadbeef", "HEAD", default);
        recreated.Path.ShouldBe(worktree.Path);
        (await manager.ReadVerificationCreationAsync(recreated.Path, default)).ShouldNotBeNull();
        var registrations = await GitTestEnvironment.RunGitAsync(env.RepoPath, "worktree", "list", "--porcelain");
        registrations.ShouldContain(RegistrationLine(recreated.Path));
        registrations.ShouldNotContain("locked initializing");
        File.Exists(Path.Combine(recreated.Path, "README.md")).ShouldBeTrue();
    }

    [Test]
    public async Task C1448_ListMarksAnInterruptedCreationIncomplete()
    {
        // CARD-1448 D-1: the listing must say the creation never completed, or the dispatcher adopts it.
        using var env = await GitTestEnvironment.CreateAsync();
        var manager = BuildManager(env.WorktreeRoot);
        var complete = await manager.CreateAsync(env.RepoPath, "task-cafebabe", "HEAD", default);
        var interrupted = await manager.CreateAsync(env.RepoPath, "task-deadbeef", "HEAD", default);
        InterruptedWorktreeCreation.Simulate(env.WorktreeRoot, interrupted.Path);

        var listed = await manager.ListAsync(env.RepoPath, default);
        listed.Single(w => w.Path == interrupted.Path).CreationIncomplete.ShouldBeTrue("interrupted-creation-listed-incomplete");
        listed.Single(w => w.Path == complete.Path).CreationIncomplete.ShouldBeFalse("complete-creation-listed-complete");
    }

    [Test]
    public async Task C1448_InterruptedCreationIsRecreatedFresh()
    {
        // CARD-1448 D-2: an interrupted add (locked initializing, partial checkout, intent incomplete,
        // branch still at InitialSha) is removed and added again: full, unlocked, complete, same branch at base.
        using var env = await GitTestEnvironment.CreateAsync();
        var manager = BuildManager(env.WorktreeRoot);
        var baseSha = (await GitTestEnvironment.RunGitAsync(env.RepoPath, "rev-parse", "HEAD")).Trim();
        var first = await manager.CreateAsync(env.RepoPath, "task-deadbeef", "HEAD", default);
        InterruptedWorktreeCreation.Simulate(env.WorktreeRoot, first.Path);

        var again = await manager.CreateAsync(env.RepoPath, "task-deadbeef", "HEAD", default);

        again.Path.ShouldBe(first.Path);
        again.Branch.ShouldBe("feat/card-task-deadbeef");
        File.Exists(Path.Combine(again.Path, "README.md")).ShouldBeTrue("full-checkout");
        (await GitTestEnvironment.RunGitAsync(again.Path, "status", "--porcelain")).ShouldBeEmpty("clean-checkout");
        (await manager.ScanDelegateWorktreesAsync(env.RepoPath, default)).Single().Locked.ShouldBeFalse("unlocked");
        (await GitTestEnvironment.RunGitAsync(env.RepoPath, "rev-parse", "refs/heads/feat/card-task-deadbeef")).Trim()
            .ShouldBe(baseSha, "branch-at-base");
        (await manager.ReadVerificationCreationAsync(again.Path, default)).ShouldNotBeNull("creation-complete");
    }

    [Test]
    public async Task C1448_InterruptedCreationWithoutDirectoryIsRecreated()
    {
        // CARD-1448 D-2: the 273b3a0d shape - locked initializing registration, no directory at all.
        using var env = await GitTestEnvironment.CreateAsync();
        var manager = BuildManager(env.WorktreeRoot);
        var first = await manager.CreateAsync(env.RepoPath, "task-deadbeef", "HEAD", default);
        InterruptedWorktreeCreation.Simulate(env.WorktreeRoot, first.Path);
        Directory.Delete(first.Path, recursive: true);

        var again = await manager.CreateAsync(env.RepoPath, "task-deadbeef", "HEAD", default);

        File.Exists(Path.Combine(again.Path, "README.md")).ShouldBeTrue("full-checkout");
        (await manager.ScanDelegateWorktreesAsync(env.RepoPath, default)).Single().Locked.ShouldBeFalse("unlocked");
        (await manager.ReadVerificationCreationAsync(again.Path, default)).ShouldNotBeNull("creation-complete");
    }

    [Test]
    public async Task C648_Packed_refs_lock_preserves_interrupted_creation_until_operator_recovery()
    {
        using var env = await GitTestEnvironment.CreateAsync();
        var manager = BuildManager(env.WorktreeRoot);
        var first = await manager.CreateAsync(env.RepoPath, "task-deadbeef", "HEAD", default);
        var admin = InterruptedWorktreeCreation.Simulate(env.WorktreeRoot, first.Path);
        var held = Path.Combine(env.RepoPath, ".git", "packed-refs.lock");
        File.WriteAllText(held, "foreign writer");

        var refusal = await Should.ThrowAsync<ConflictException>(
            () => manager.CreateAsync(env.RepoPath, "task-deadbeef", "HEAD", default));

        File.Exists(Path.Combine(first.Path, ".git")).ShouldBeTrue();
        File.ReadAllText(Path.Combine(admin, "locked")).ShouldBe("initializing");
        File.ReadAllText(held).ShouldBe("foreign writer");
        refusal.Message.ShouldContain("packed-refs.lock");
        refusal.Message.ShouldContain("no Git process");
        File.Move(held, held + ".kept");
        var recovered = await manager.CreateAsync(env.RepoPath, "task-deadbeef", "HEAD", default);
        recovered.Branch.ShouldBe(first.Branch);
        File.Exists(Path.Combine(recovered.Path, "README.md")).ShouldBeTrue();
    }

    [Test]
    public async Task C1448_OtherLockReasonRemovesNothing()
    {
        using var env = await GitTestEnvironment.CreateAsync();
        var manager = BuildManager(env.WorktreeRoot);
        var baseSha = (await GitTestEnvironment.RunGitAsync(env.RepoPath, "rev-parse", "HEAD")).Trim();
        var first = await manager.CreateAsync(env.RepoPath, "task-deadbeef", "HEAD", default);
        var admin = InterruptedWorktreeCreation.Simulate(env.WorktreeRoot, first.Path, "operator hold");

        await Should.ThrowAsync<ConflictException>(() => manager.CreateAsync(env.RepoPath, "task-deadbeef", "HEAD", default));

        Directory.Exists(first.Path).ShouldBeTrue("directory-kept");
        File.Exists(Path.Combine(first.Path, "README.md")).ShouldBeFalse("checkout-untouched");
        File.ReadAllText(Path.Combine(admin, "locked")).ShouldBe("operator hold");
        (await GitTestEnvironment.RunGitAsync(env.RepoPath, "rev-parse", "refs/heads/feat/card-task-deadbeef")).Trim()
            .ShouldBe(baseSha, "branch-kept");
        (await manager.ReadVerificationCreationAsync(first.Path, default)).ShouldBeNull("intent-kept-incomplete");
    }

    [Test]
    public async Task C1448_MovedBranchRemovesNothing()
    {
        using var env = await GitTestEnvironment.CreateAsync();
        var manager = BuildManager(env.WorktreeRoot);
        var first = await manager.CreateAsync(env.RepoPath, "task-deadbeef", "HEAD", default);
        var admin = InterruptedWorktreeCreation.Simulate(env.WorktreeRoot, first.Path);
        await File.WriteAllTextAsync(Path.Combine(env.RepoPath, "work.md"), "work\n");
        await GitTestEnvironment.RunGitAsync(env.RepoPath, "add", "work.md");
        await GitTestEnvironment.RunGitAsync(env.RepoPath, "commit", "-m", "work");
        var moved = (await GitTestEnvironment.RunGitAsync(env.RepoPath, "rev-parse", "HEAD")).Trim();
        await GitTestEnvironment.RunGitAsync(env.RepoPath, "update-ref", "refs/heads/feat/card-task-deadbeef", moved);

        await Should.ThrowAsync<ConflictException>(() => manager.CreateAsync(env.RepoPath, "task-deadbeef", "HEAD", default));

        Directory.Exists(first.Path).ShouldBeTrue("directory-kept");
        File.ReadAllText(Path.Combine(admin, "locked")).ShouldBe("initializing");
        (await GitTestEnvironment.RunGitAsync(env.RepoPath, "rev-parse", "refs/heads/feat/card-task-deadbeef")).Trim()
            .ShouldBe(moved, "moved-branch-kept");
        (await manager.ReadVerificationCreationAsync(first.Path, default)).ShouldBeNull("intent-kept-incomplete");
    }

    [Test]
    public async Task C1502_CompleteCheckoutStillMarkedIncompleteIsHealed()
    {
        // CARD-1502 (A): the process died between `worktree add` returning and the final save. The
        // checkout is complete and unlocked; the flag is cleared so the caller adopts it, nothing removed.
        using var env = await GitTestEnvironment.CreateAsync();
        var manager = BuildManager(env.WorktreeRoot);
        var first = await manager.CreateAsync(env.RepoPath, "task-deadbeef", "HEAD", default);
        await File.WriteAllTextAsync(Path.Combine(first.Path, "work.md"), "work\n");
        await GitTestEnvironment.RunGitAsync(first.Path, "add", "work.md");
        await GitTestEnvironment.RunGitAsync(first.Path, "commit", "-m", "work");
        var tip = (await GitTestEnvironment.RunGitAsync(first.Path, "rev-parse", "HEAD")).Trim();
        var admin = InterruptedWorktreeCreation.DiedBeforeFinalSave(env.WorktreeRoot, first.Path);

        await Should.ThrowAsync<ConflictException>(() => manager.CreateAsync(env.RepoPath, "task-deadbeef", "HEAD", default));

        (await manager.ListAsync(env.RepoPath, default)).Single().CreationIncomplete.ShouldBeFalse("healed-listed-complete");
        var creation = (await manager.ReadVerificationCreationAsync(first.Path, default)).ShouldNotBeNull("healed-creation-complete");
        creation.GitDirectory.ShouldBe(admin);
        File.Exists(Path.Combine(first.Path, "work.md")).ShouldBeTrue("work-kept");
        (await GitTestEnvironment.RunGitAsync(env.RepoPath, "rev-parse", "refs/heads/feat/card-task-deadbeef")).Trim()
            .ShouldBe(tip, "branch-kept");
    }

    [Test]
    public async Task C1502_HealRefusesWithoutAnIndex()
    {
        using var env = await GitTestEnvironment.CreateAsync();
        var manager = BuildManager(env.WorktreeRoot);
        var first = await manager.CreateAsync(env.RepoPath, "task-deadbeef", "HEAD", default);
        var admin = InterruptedWorktreeCreation.DiedBeforeFinalSave(env.WorktreeRoot, first.Path);
        File.Delete(Path.Combine(admin, "index"));

        await Should.ThrowAsync<ConflictException>(() => manager.CreateAsync(env.RepoPath, "task-deadbeef", "HEAD", default));

        (await manager.ListAsync(env.RepoPath, default)).Single().CreationIncomplete.ShouldBeTrue("not-healed");
        File.Exists(Path.Combine(first.Path, "README.md")).ShouldBeTrue("checkout-kept");
    }

    [Test]
    public async Task C1502_HealRefusesABranchNotDescendedFromItsStart()
    {
        using var env = await GitTestEnvironment.CreateAsync();
        var manager = BuildManager(env.WorktreeRoot);
        var first = await manager.CreateAsync(env.RepoPath, "task-deadbeef", "HEAD", default);
        InterruptedWorktreeCreation.DiedBeforeFinalSave(env.WorktreeRoot, first.Path);
        const string emptyTree = "4b825dc642cb6eb9a060e54bf8d69288fbee4904"; // git's built-in empty tree
        var orphan = (await GitTestEnvironment.RunGitAsync(first.Path, "commit-tree", emptyTree, "-m", "unrelated")).Trim();
        await GitTestEnvironment.RunGitAsync(first.Path, "reset", "--hard", orphan);

        await Should.ThrowAsync<ConflictException>(() => manager.CreateAsync(env.RepoPath, "task-deadbeef", "HEAD", default));

        (await manager.ListAsync(env.RepoPath, default)).Single().CreationIncomplete.ShouldBeTrue("not-healed");
        (await GitTestEnvironment.RunGitAsync(env.RepoPath, "rev-parse", "refs/heads/feat/card-task-deadbeef")).Trim()
            .ShouldBe(orphan, "branch-kept");
    }

    [Test]
    public async Task C1502_CompleteRecordStillLockedInitializingRemovesNothing()
    {
        // CARD-1502 (B): only an incomplete intent is ever recovered; a complete one locked
        // `initializing` over a partial checkout is refused and left exactly as it is.
        using var env = await GitTestEnvironment.CreateAsync();
        var manager = BuildManager(env.WorktreeRoot);
        var baseSha = (await GitTestEnvironment.RunGitAsync(env.RepoPath, "rev-parse", "HEAD")).Trim();
        var first = await manager.CreateAsync(env.RepoPath, "task-deadbeef", "HEAD", default);
        var admin = InterruptedWorktreeCreation.Simulate(env.WorktreeRoot, first.Path, markIncomplete: false);

        await Should.ThrowAsync<ConflictException>(() => manager.CreateAsync(env.RepoPath, "task-deadbeef", "HEAD", default));

        Directory.Exists(first.Path).ShouldBeTrue("directory-kept");
        File.ReadAllText(Path.Combine(admin, "locked")).ShouldBe("initializing");
        (await GitTestEnvironment.RunGitAsync(env.RepoPath, "rev-parse", "refs/heads/feat/card-task-deadbeef")).Trim()
            .ShouldBe(baseSha, "branch-kept");
        (await manager.ReadVerificationCreationAsync(first.Path, default)).ShouldNotBeNull("record-kept-complete");
    }

    [Test]
    public async Task C1502_NoDirectoryRecoveryLeavesSiblingRegistrationsAlone()
    {
        // CARD-1502 (B): the no-directory recovery deletes only its own admin folder, never a
        // sibling's (live or missing) and never a repository-wide prune.
        using var env = await GitTestEnvironment.CreateAsync();
        var manager = BuildManager(env.WorktreeRoot);
        var live = await manager.CreateAsync(env.RepoPath, "task-cafebabe", "HEAD", default);
        var missing = await manager.CreateAsync(env.RepoPath, "task-aabbccdd", "HEAD", default);
        var interrupted = await manager.CreateAsync(env.RepoPath, "task-deadbeef", "HEAD", default);
        var liveAdmin = InterruptedWorktreeCreation.AdminDirectory(live.Path);
        var missingAdmin = InterruptedWorktreeCreation.AdminDirectory(missing.Path);
        Directory.Delete(missing.Path, recursive: true);
        InterruptedWorktreeCreation.Simulate(env.WorktreeRoot, interrupted.Path);
        Directory.Delete(interrupted.Path, recursive: true);

        await manager.CreateAsync(env.RepoPath, "task-deadbeef", "HEAD", default);

        Directory.Exists(liveAdmin).ShouldBeTrue("live-sibling-admin-kept");
        Directory.Exists(missingAdmin).ShouldBeTrue("missing-sibling-admin-kept");
        var porcelain = await GitTestEnvironment.RunGitAsync(env.RepoPath, "worktree", "list", "--porcelain");
        porcelain.ShouldContain(RegistrationLine(live.Path), customMessage: "live-sibling-registered");
        porcelain.ShouldContain(RegistrationLine(missing.Path), customMessage: "missing-sibling-registered");
        (await GitTestEnvironment.RunGitAsync(live.Path, "status", "--porcelain")).ShouldBeEmpty("live-sibling-usable");
    }

    [Test]
    public async Task C1502_BranchCheckedOutElsewhereRemovesNothing()
    {
        // CARD-1502 (D): the recovery deletes the branch, so another checkout of it refuses first.
        using var env = await GitTestEnvironment.CreateAsync();
        var manager = BuildManager(env.WorktreeRoot);
        var baseSha = (await GitTestEnvironment.RunGitAsync(env.RepoPath, "rev-parse", "HEAD")).Trim();
        var first = await manager.CreateAsync(env.RepoPath, "task-deadbeef", "HEAD", default);
        var admin = InterruptedWorktreeCreation.Simulate(env.WorktreeRoot, first.Path);
        await GitTestEnvironment.RunGitAsync(env.RepoPath, "checkout", "--ignore-other-worktrees", "feat/card-task-deadbeef");

        await Should.ThrowAsync<ConflictException>(() => manager.CreateAsync(env.RepoPath, "task-deadbeef", "HEAD", default));

        Directory.Exists(first.Path).ShouldBeTrue("directory-kept");
        File.ReadAllText(Path.Combine(admin, "locked")).ShouldBe("initializing");
        (await GitTestEnvironment.RunGitAsync(env.RepoPath, "rev-parse", "refs/heads/feat/card-task-deadbeef")).Trim()
            .ShouldBe(baseSha, "branch-kept");
        (await manager.ReadVerificationCreationAsync(first.Path, default)).ShouldBeNull("intent-kept-incomplete");
    }

    [Test]
    public async Task WorktreeManager_create_produces_worktree_under_root()
    {
        await GitTestEnvironment.SkipIfGitUnavailableAsync();
        var env = await GitTestEnvironment.CreateAsync();

        try
        {
            var manager = BuildManager(env.WorktreeRoot);

            var worktree = await manager.CreateAsync(env.RepoPath, "E03-001", "HEAD", CancellationToken.None);

            WorktreeManager.IsPathUnderRoot(worktree.Path, env.WorktreeRoot).ShouldBeTrue();
            Directory.Exists(worktree.Path).ShouldBeTrue();
            worktree.Branch.ShouldBe("feat/card-E03-001");
            (await GitTestEnvironment.RunGitAsync(worktree.Path, "branch", "--show-current"))
                .Trim()
                .ShouldBe("feat/card-E03-001");

            var metadataDir = Path.Combine(env.WorktreeRoot, ".antiphon", "worktrees");
            Directory.EnumerateFiles(metadataDir, "*.json").Count().ShouldBe(1);
        }
        finally
        {
            env.Dispose();
        }
    }

    [Test]
    public async Task WorktreeManager_list_returns_only_worktrees_under_root()
    {
        await GitTestEnvironment.SkipIfGitUnavailableAsync();
        var env = await GitTestEnvironment.CreateAsync();
        var outsideRoot = Path.Combine(env.TempRoot, "outside-worktree");

        try
        {
            var manager = BuildManager(env.WorktreeRoot);
            var managed = await manager.CreateAsync(env.RepoPath, "E03-002", "HEAD", CancellationToken.None);
            await GitTestEnvironment.RunGitAsync(
                env.RepoPath,
                "worktree",
                "add",
                "-b",
                "feat/card-outside",
                outsideRoot,
                "HEAD");

            var listed = await manager.ListAsync(env.RepoPath, CancellationToken.None);

            listed.Select(w => w.Path).ShouldContain(managed.Path);
            listed.Select(w => w.Path).ShouldNotContain(Path.GetFullPath(outsideRoot));
        }
        finally
        {
            await GitTestEnvironment.TryRunGitAsync(env.RepoPath, "worktree", "remove", "--force", outsideRoot);
            await GitTestEnvironment.TryRunGitAsync(env.RepoPath, "branch", "-D", "feat/card-outside");
            env.Dispose();
        }
    }

    [Test]
    public async Task WorktreeManager_raw_remove_refuses_without_authority()
    {
        await GitTestEnvironment.SkipIfGitUnavailableAsync();
        var env = await GitTestEnvironment.CreateAsync();

        try
        {
            var manager = BuildManager(env.WorktreeRoot);
            await GitTestEnvironment.RunGitAsync(env.RepoPath, "branch", "unrelated");
            var worktree = await manager.CreateAsync(env.RepoPath, "E03-003", "HEAD", CancellationToken.None);
            var registrations = await GitTestEnvironment.RunGitAsync(env.RepoPath, "worktree", "list", "--porcelain", "-z");

            var refusal = await Should.ThrowAsync<InvalidOperationException>(() =>
                manager.RemoveAsync(env.RepoPath, worktree.Path, CancellationToken.None));
            refusal.Message.ShouldBe("typed_removal_authority_required");

            Directory.Exists(worktree.Path).ShouldBeTrue();
            (await GitTestEnvironment.RunGitAsync(env.RepoPath, "worktree", "list", "--porcelain", "-z"))
                .ShouldBe(registrations, "a refused removal must preserve every registration");
            LandingGit.ParseRegistrations(registrations)
                .ShouldContain(r => LandingGit.PathsEqual(r.Path, worktree.Path));
            (await GitTestEnvironment.RunGitAsync(env.RepoPath, "branch", "--list", "feat/card-E03-003"))
                .ShouldContain(worktree.Branch);
            (await GitTestEnvironment.RunGitAsync(env.RepoPath, "branch", "--list", "unrelated"))
                .ShouldContain("unrelated");
        }
        finally
        {
            env.Dispose();
        }
    }

    [Test]
    public async Task WorktreeManager_raw_remove_preserves_unregistered_leftover_directory()
    {
        await GitTestEnvironment.SkipIfGitUnavailableAsync();
        var env = await GitTestEnvironment.CreateAsync();

        try
        {
            var manager = BuildManager(env.WorktreeRoot);
            var worktree = await manager.CreateAsync(env.RepoPath, "E03-007", "HEAD", CancellationToken.None);

            GitTestEnvironment.UnregisterWorktreeLeavingDirectory(worktree.Path);
            Directory.Exists(worktree.Path).ShouldBeTrue();

            var refused = await GitTestEnvironment.RunGitCaptureAsync(
                env.RepoPath, "worktree", "remove", "--force", worktree.Path);
            refused.ExitCode.ShouldBe(128);
            refused.Stderr.ShouldContain("is not a working tree");

            var refusal = await Should.ThrowAsync<InvalidOperationException>(() =>
                manager.RemoveAsync(env.RepoPath, worktree.Path, CancellationToken.None));
            refusal.Message.ShouldBe("typed_removal_authority_required");

            Directory.Exists(worktree.Path).ShouldBeTrue();
            (await GitTestEnvironment.RunGitAsync(env.RepoPath, "worktree", "list", "--porcelain"))
                .ShouldNotContain(RegistrationLine(worktree.Path));
            (await GitTestEnvironment.RunGitAsync(env.RepoPath, "branch", "--list", "feat/card-E03-007"))
                .ShouldContain(worktree.Branch);
            var metadataDir = Path.Combine(env.WorktreeRoot, ".antiphon", "worktrees");
            Directory.EnumerateFiles(metadataDir, "*.json").ShouldNotBeEmpty();
        }
        finally
        {
            env.Dispose();
        }
    }

    [Test]
    public async Task ScanDelegateWorktrees_names_a_locked_registration_whose_directory_is_gone()
    {
        await GitTestEnvironment.SkipIfGitUnavailableAsync();
        var env = await GitTestEnvironment.CreateAsync();

        try
        {
            var manager = BuildManager(env.WorktreeRoot);
            var worktree = await manager.CreateAsync(env.RepoPath, "task-aabbccdd", "HEAD", CancellationToken.None);
            await GitTestEnvironment.RunGitAsync(env.RepoPath, "worktree", "lock", "--reason", "initializing", worktree.Path);
            Directory.Delete(worktree.Path, recursive: true);

            var scan = await manager.ScanDelegateWorktreesAsync(env.RepoPath, CancellationToken.None);
            var entry = scan.ShouldHaveSingleItem();
            entry.Branch.ShouldBe("feat/card-task-aabbccdd");
            entry.ShortId.ShouldBe("aabbccdd");
            entry.Registered.ShouldBeTrue();
            entry.Locked.ShouldBeTrue();
            entry.LockReason.ShouldBe("initializing");
            entry.DirectoryExists.ShouldBeFalse();
            entry.GitFileExists.ShouldBeFalse();

            Directory.Exists(worktree.Path).ShouldBeFalse();
            (await GitTestEnvironment.RunGitAsync(env.RepoPath, "worktree", "list", "--porcelain"))
                .ShouldContain("feat/card-task-aabbccdd");
        }
        finally
        {
            env.Dispose();
        }
    }

    [Test]
    public async Task ScanDelegateWorktrees_names_a_dangling_task_branch_and_ignores_card_spawn()
    {
        await GitTestEnvironment.SkipIfGitUnavailableAsync();
        var env = await GitTestEnvironment.CreateAsync();

        try
        {
            var manager = BuildManager(env.WorktreeRoot);
            await manager.CreateAsync(env.RepoPath, "E03-scan", "HEAD", CancellationToken.None);
            await GitTestEnvironment.RunGitAsync(env.RepoPath, "branch", "feat/card-task-cafebabe");

            var scan = await manager.ScanDelegateWorktreesAsync(env.RepoPath, CancellationToken.None);
            var entry = scan.ShouldHaveSingleItem();
            entry.Branch.ShouldBe("feat/card-task-cafebabe");
            entry.Registered.ShouldBeFalse();
            entry.DirectoryExists.ShouldBeFalse();
            scan.ShouldNotContain(e => e.Branch.Contains("E03-scan", StringComparison.Ordinal));
        }
        finally
        {
            env.Dispose();
        }
    }

    [Test]
    public async Task WorktreeManager_remove_still_throws_when_the_worktree_is_locked()
    {
        await GitTestEnvironment.SkipIfGitUnavailableAsync();
        var env = await GitTestEnvironment.CreateAsync();

        try
        {
            var manager = BuildManager(env.WorktreeRoot);
            var worktree = await manager.CreateAsync(env.RepoPath, "E03-008", "HEAD", CancellationToken.None);
            await GitTestEnvironment.RunGitAsync(env.RepoPath, "worktree", "lock", worktree.Path);

            var ex = await Should.ThrowAsync<InvalidOperationException>(() =>
                manager.RemoveAsync(env.RepoPath, worktree.Path, CancellationToken.None));

            ex.Message.ShouldBe("typed_removal_authority_required");
            Directory.Exists(worktree.Path).ShouldBeTrue();
        }
        finally
        {
            env.Dispose();
        }
    }

    [Test]
    public async Task WorktreeManager_raw_remove_preserves_unmerged_directory_and_branch()
    {
        await GitTestEnvironment.SkipIfGitUnavailableAsync();
        var env = await GitTestEnvironment.CreateAsync();

        try
        {
            var manager = BuildManager(env.WorktreeRoot);
            var worktree = await manager.CreateAsync(env.RepoPath, "E03-011", "HEAD", CancellationToken.None);
            await File.WriteAllTextAsync(Path.Combine(worktree.Path, "ahead.md"), "unique\n");
            await GitTestEnvironment.RunGitAsync(worktree.Path, "add", "ahead.md");
            await GitTestEnvironment.RunGitAsync(worktree.Path, "commit", "-m", "ahead");
            var head = (await GitTestEnvironment.RunGitAsync(env.RepoPath, "rev-parse", "--abbrev-ref", "HEAD")).Trim();

            var removal = await manager.TryRemoveAsync(
                env.RepoPath, worktree.Path, mergedInto: head, CancellationToken.None);

            removal.IsClean.ShouldBeFalse();
            removal.DirectoryGone.ShouldBeFalse();
            removal.BranchDeleted.ShouldBeFalse();
            removal.Residue.ShouldNotBeNull();
            removal.Residue.ShouldBe("typed_removal_authority_required");
            Directory.Exists(worktree.Path).ShouldBeTrue();
            (await GitTestEnvironment.RunGitAsync(env.RepoPath, "branch", "--list", worktree.Branch))
                .ShouldContain(worktree.Branch);
        }
        finally
        {
            env.Dispose();
        }
    }

    [Test]
    public async Task WorktreeManager_try_remove_reports_directory_residue_when_a_file_is_held()
    {
        await GitTestEnvironment.SkipIfGitUnavailableAsync();
        var env = await GitTestEnvironment.CreateAsync();

        try
        {
            var manager = BuildManager(env.WorktreeRoot);
            var worktree = await manager.CreateAsync(env.RepoPath, "E03-012", "HEAD", CancellationToken.None);
            var heldPath = Path.Combine(worktree.Path, "held.bin");
            await File.WriteAllTextAsync(heldPath, new string('x', 4096));
            using var held = new FileStream(heldPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

            var head = (await GitTestEnvironment.RunGitAsync(env.RepoPath, "rev-parse", "--abbrev-ref", "HEAD")).Trim();
            var removal = await manager.TryRemoveAsync(
                env.RepoPath, worktree.Path, mergedInto: head, CancellationToken.None);

            removal.IsClean.ShouldBeFalse();
            removal.DirectoryGone.ShouldBeFalse();
            Directory.Exists(worktree.Path).ShouldBeTrue();
            removal.Residue.ShouldNotBeNull();
            removal.Residue.ShouldBe("typed_removal_authority_required");
        }
        finally
        {
            env.Dispose();
        }
    }

    [Test]
    public async Task WorktreeManager_create_throws_when_branch_or_path_exists()
    {
        await GitTestEnvironment.SkipIfGitUnavailableAsync();
        var env = await GitTestEnvironment.CreateAsync();

        try
        {
            var manager = BuildManager(env.WorktreeRoot);
            await manager.CreateAsync(env.RepoPath, "E03-004", "HEAD", CancellationToken.None);

            await Should.ThrowAsync<ConflictException>(() =>
                manager.CreateAsync(env.RepoPath, "E03-004", "HEAD", CancellationToken.None));
        }
        finally
        {
            env.Dispose();
        }
    }

    [Test]
    public async Task WorktreeJanitor_preserves_stale_worktrees_without_receipt()
    {
        await GitTestEnvironment.SkipIfGitUnavailableAsync();
        var env = await GitTestEnvironment.CreateAsync();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero));

        try
        {
            var manager = BuildManager(env.WorktreeRoot, clock, staleAfterDays: 7);
            var worktree = await manager.CreateAsync(env.RepoPath, "E03-005", "HEAD", CancellationToken.None);

            clock.SetUtcNow(new DateTimeOffset(2026, 5, 10, 12, 0, 0, TimeSpan.Zero));
            var pruned = await manager.PruneStaleAsync(CancellationToken.None);

            pruned.ShouldBe(0);
            Directory.Exists(worktree.Path).ShouldBeTrue();
            (await GitTestEnvironment.RunGitAsync(env.RepoPath, "branch", "--list", "feat/card-E03-005"))
                .ShouldContain(worktree.Branch);
        }
        finally
        {
            env.Dispose();
        }
    }

    [Test]
    public async Task WorktreeJanitor_does_not_convert_raw_refusal_into_authority()
    {
        await GitTestEnvironment.SkipIfGitUnavailableAsync();
        var env = await GitTestEnvironment.CreateAsync();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero));

        try
        {
            var manager = BuildManager(env.WorktreeRoot, clock, staleAfterDays: 7);
            var worktree = await manager.CreateAsync(env.RepoPath, "E03-013", "HEAD", CancellationToken.None);
            await GitTestEnvironment.RunGitAsync(env.RepoPath, "worktree", "lock", worktree.Path);

            var first = await manager.TryRemoveAsync(
                env.RepoPath, worktree.Path, mergedInto: null, CancellationToken.None);
            first.IsClean.ShouldBeFalse();
            first.Residue.ShouldNotBeNull();
            first.Residue.ShouldBe("typed_removal_authority_required");

            clock.SetUtcNow(new DateTimeOffset(2026, 5, 1, 12, 1, 0, TimeSpan.Zero));
            (await manager.PruneStaleAsync(CancellationToken.None)).ShouldBe(0);
            Directory.Exists(worktree.Path).ShouldBeTrue();

            await GitTestEnvironment.RunGitAsync(env.RepoPath, "worktree", "unlock", worktree.Path);
            var pruned = await manager.PruneStaleAsync(CancellationToken.None);

            pruned.ShouldBe(0);
            Directory.Exists(worktree.Path).ShouldBeTrue();
            (await GitTestEnvironment.RunGitAsync(env.RepoPath, "branch", "--list", "feat/card-E03-013"))
                .ShouldContain(worktree.Branch);
        }
        finally
        {
            env.Dispose();
        }
    }

    [Test]
    public async Task WorktreeJanitor_preserves_stale_unregistered_leftover_directory()
    {
        await GitTestEnvironment.SkipIfGitUnavailableAsync();
        var env = await GitTestEnvironment.CreateAsync();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero));

        try
        {
            var manager = BuildManager(env.WorktreeRoot, clock, staleAfterDays: 7);
            var worktree = await manager.CreateAsync(env.RepoPath, "E03-009", "HEAD", CancellationToken.None);

            GitTestEnvironment.UnregisterWorktreeLeavingDirectory(worktree.Path);
            Directory.Exists(worktree.Path).ShouldBeTrue();

            clock.SetUtcNow(new DateTimeOffset(2026, 5, 10, 12, 0, 0, TimeSpan.Zero));
            var pruned = await manager.PruneStaleAsync(CancellationToken.None);

            pruned.ShouldBe(0);
            Directory.Exists(worktree.Path).ShouldBeTrue();
            (await GitTestEnvironment.RunGitAsync(env.RepoPath, "branch", "--list", "feat/card-E03-009"))
                .ShouldContain(worktree.Branch);
            var metadataDir = Path.Combine(env.WorktreeRoot, ".antiphon", "worktrees");
            Directory.EnumerateFiles(metadataDir, "*.json").ShouldNotBeEmpty();
        }
        finally
        {
            env.Dispose();
        }
    }

    [Test]
    public async Task WorktreeManager_touch_updates_last_touched_metadata()
    {
        await GitTestEnvironment.SkipIfGitUnavailableAsync();
        var env = await GitTestEnvironment.CreateAsync();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero));

        try
        {
            var manager = BuildManager(env.WorktreeRoot, clock);
            var worktree = await manager.CreateAsync(env.RepoPath, "E03-006", "HEAD", CancellationToken.None);

            var touchedAt = new DateTimeOffset(2026, 5, 2, 12, 0, 0, TimeSpan.Zero);
            clock.SetUtcNow(touchedAt);
            await manager.TouchAsync(worktree.Path, CancellationToken.None);

            var listed = await manager.ListAsync(env.RepoPath, CancellationToken.None);
            listed.Single(w => w.Path == worktree.Path).LastTouchedAt.ShouldBe(touchedAt);
        }
        finally
        {
            env.Dispose();
        }
    }

    internal static WorktreeManager BuildManager(
        string worktreeRoot,
        TimeProvider? timeProvider = null,
        int staleAfterDays = 7)
    {
        var settings = Options.Create(new GitSettings
        {
            WorktreeBasePath = worktreeRoot,
            WorktreeStaleAfterDays = staleAfterDays,
            WorktreeJanitorIntervalHours = 24
        });

        return new WorktreeManager(
            settings,
            timeProvider ?? TimeProvider.System,
            NullLogger<WorktreeManager>.Instance);
    }

    private sealed class MutableTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow;

        public MutableTimeProvider(DateTimeOffset utcNow)
        {
            _utcNow = utcNow;
        }

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void SetUtcNow(DateTimeOffset utcNow)
        {
            _utcNow = utcNow;
        }
    }

    internal sealed class GitTestEnvironment : IDisposable
    {
        private GitTestEnvironment(string tempRoot, string repoPath, string worktreeRoot)
        {
            TempRoot = tempRoot;
            RepoPath = repoPath;
            WorktreeRoot = worktreeRoot;
        }

        public string TempRoot { get; }
        public string RepoPath { get; }
        public string WorktreeRoot { get; }

        public static async Task SkipIfGitUnavailableAsync()
        {
            try
            {
                await RunProcessAsync(Path.GetTempPath(), "git", ["--version"], throwOnError: true);
            }
            catch (Exception ex)
            {
                throw new SkipTestException($"git is required for WorktreeManager integration tests: {ex.Message}");
            }
        }

        public static async Task<GitTestEnvironment> CreateAsync()
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), $"antiphon-worktree-tests-{Guid.NewGuid():N}");
            var repoPath = Path.Combine(tempRoot, "repo");
            var worktreeRoot = Path.Combine(tempRoot, "worktrees");
            Directory.CreateDirectory(repoPath);
            Directory.CreateDirectory(worktreeRoot);

            await RunGitAsync(repoPath, "init");
            await RunGitAsync(repoPath, "config", "user.email", "test@antiphon.dev");
            await RunGitAsync(repoPath, "config", "user.name", "Antiphon Test");
            await File.WriteAllTextAsync(Path.Combine(repoPath, "README.md"), "# Test Repo");
            await RunGitAsync(repoPath, "add", "README.md");
            await RunGitAsync(repoPath, "commit", "-m", "Initial commit");

            return new GitTestEnvironment(tempRoot, repoPath, worktreeRoot);
        }

        public static async Task<string> RunGitAsync(string workingDirectory, params string[] arguments)
        {
            var result = await RunProcessAsync(workingDirectory, "git", arguments, throwOnError: true);
            return result.Stdout;
        }

        public static async Task<(int ExitCode, string Stdout, string Stderr)> RunGitCaptureAsync(
            string workingDirectory, params string[] arguments)
        {
            var result = await RunProcessAsync(workingDirectory, "git", arguments, throwOnError: false);
            return (result.ExitCode, result.Stdout, result.Stderr);
        }

        public static void UnregisterWorktreeLeavingDirectory(string worktreePath)
        {
            var gitFile = Path.Combine(worktreePath, ".git");
            if (!File.Exists(gitFile))
                throw new InvalidOperationException($"Worktree {worktreePath} has no .git file.");

            var contents = File.ReadAllText(gitFile);
            const string prefix = "gitdir:";
            var line = contents.Replace("\r\n", "\n", StringComparison.Ordinal)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault(l => l.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"Worktree {worktreePath} .git file has no gitdir line: {contents}");

            var adminDir = Path.GetFullPath(line[prefix.Length..].Trim());
            if (!Directory.Exists(adminDir))
                throw new InvalidOperationException($"Worktree admin dir {adminDir} does not exist.");

            DeleteDirectory(adminDir);
        }

        public static async Task TryRunGitAsync(string workingDirectory, params string[] arguments)
        {
            try
            {
                if (Directory.Exists(workingDirectory))
                    await RunProcessAsync(workingDirectory, "git", arguments, throwOnError: false);
            }
            catch
            {
                // Best-effort cleanup only.
            }
        }

        private static async Task<(int ExitCode, string Stdout, string Stderr)> RunProcessAsync(
            string workingDirectory,
            string fileName,
            IReadOnlyList<string> arguments,
            bool throwOnError)
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            foreach (var argument in arguments)
                psi.ArgumentList.Add(argument);
            // The fixture's own git starts no auto-maintenance child (as the manager's git does not). Config is the
            // host's for both sides alike, as for every git-lane class.
            Antiphon.Server.Application.Services.ServerGitProcess.DisableAutoMaintenance(psi);

            using var process = Process.Start(psi)
                ?? throw new InvalidOperationException($"Failed to start {fileName}.");

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            var stdout = await stdoutTask;
            var stderr = await stderrTask;

            if (throwOnError && process.ExitCode != 0)
                throw new InvalidOperationException(
                    $"{fileName} {string.Join(" ", arguments)} failed with exit code {process.ExitCode}: {stderr}");

            return (process.ExitCode, stdout, stderr);
        }

        public void Dispose()
        {
            DeleteDirectory(TempRoot);
        }

        private static void DeleteDirectory(string path)
        {
            if (!Directory.Exists(path))
                return;

            try
            {
                foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                    File.SetAttributes(file, FileAttributes.Normal);

                Directory.Delete(path, recursive: true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }
}

/// <summary>
/// CARD-1421 strict lane: the worktree tests whose git starts a non-git child (a smudge filter run through the shell,
/// a push into a local bare remote through `sh -c git-receive-pack`), kept apart so the rest of the manager's git
/// integration tests share the git-only lane.
/// </summary>
[Category("GitIntegration")]
[Category("Integration")]
[ParallelLimiter<Antiphon.Tests.TestHelpers.ProcessSpawnLimit>]
[Category("Slow")]
public class WorktreeManagerFilterChildTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [NotInParallel] // Other concurrent spawns can inherit the Linux journal lock.
    [Timeout(45_000)]
    public async Task Finished_git_root_joins_its_pipe_holder_on_cancel_or_timeout(bool timeLimit, CancellationToken ct)
    {
        using var repo = await ScratchGitRepo.CreateSeededWithOriginAsync("c2858-worktree", "README.md", "seed");
        await using var owner = new FixtureHolderConnection();
        var staged = TestHelperOutput.PathOf("Antiphon.CustodyTestChild", "Antiphon.CustodyTestChild");
        static string Quote(string value) => "'" + value.Replace('\\', '/').Replace("'", "'\\''", StringComparison.Ordinal) + "'";
        var invocation = OperatingSystem.IsWindows()
            ? Quote(staged + ".exe")
            : Quote(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet") + " " + Quote(staged + ".dll");
        await ScratchGitRepo.WriteExecutableHookAsync(Path.Combine(repo.Path, ".git", "hooks", "post-checkout"),
            $"#!/bin/sh\n{invocation} {FixtureHolderProtocol.Command} {owner.PipeName} {owner.Nonce} &\nexit 0\n");

        var clock = new FakeTimeProvider();
        var settings = Options.Create(new GitSettings { WorktreeBasePath = repo.WorktreeRoot });
        var addStarted = new TaskCompletionSource<Process>(TaskCreationOptions.RunContinuationsAsynchronously);
        var manager = new WorktreeManager(settings, clock, NullLogger<WorktreeManager>.Instance)
        {
            StartProcess = start =>
            {
                var process = Process.Start(start);
                if (process is not null && start.ArgumentList.Take(2).SequenceEqual(["worktree", "add"]))
                    addStarted.SetResult(process);
                return process;
            },
        };

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var creation = manager.CreateAsync(repo.Path, "task-deadbeef", "HEAD", cancel.Token);
        try
        {
            var root = await addStarted.Task.WaitAsync(ct);
            await root.WaitForExitAsync(ct);
            var holder = await owner.AcceptAsync(ct);
            holder.HasExited.ShouldBeFalse("the exact hook child still holds redirected output after Git exits");
            creation.IsCompleted.ShouldBeFalse();

            var children = Path.Combine(repo.Path, ".git", "antiphon", "children");
            var journal = Directory.GetFiles(children, "*.json").ShouldHaveSingleItem();
            if (timeLimit)
            {
                clock.Advance(TimeSpan.FromSeconds(settings.Value.WorktreeAddTimeoutSeconds));
                await Should.ThrowAsync<GitCommandTimeoutException>(() => creation);
            }
            else
            {
                cancel.Cancel();
                await Should.ThrowAsync<OperationCanceledException>(() => creation);
            }

            if (OperatingSystem.IsLinux())
                holder.HasExited.ShouldBeTrue("the marker census reaches the reparented hook child");

            var deleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var watcher = new FileSystemWatcher(children, Path.GetFileName(journal));
            watcher.Deleted += (_, _) => deleted.TrySetResult();
            watcher.EnableRaisingEvents = true;
            if (!holder.HasExited)
            {
                File.Exists(journal).ShouldBeTrue("an unconfirmed holder must keep the repository fenced");
                await using var fenced = await new RepositoryMutationLease(new LandingGit()).TryAcquireAsync(repo.Path, ct);
                fenced.ShouldBeNull();
                await owner.StopAsync();
            }

            if (File.Exists(journal)) await deleted.Task.WaitAsync(ct);
            await using var next = await new RepositoryMutationLease(new LandingGit()).TryAcquireAsync(repo.Path, ct);
            next.ShouldNotBeNull("the next mutation can proceed after the actual pipe holder exits");
        }
        finally
        {
            cancel.Cancel();
            await owner.StopAsync();
            try { await creation; }
            catch (Exception ex) when (ex is OperationCanceledException or GitCommandTimeoutException) { }
        }
    }

    [Test]
    public async Task C1502_RollbackWarnsWhenItSkipsALockedRegistration()
    {
        // CARD-1448 D-3: a real `worktree add` killed mid-checkout (a slow smudge filter past the
        // add timeout) leaves `locked initializing`; the rollback skips it and says so.
        using var env = await WorktreeManagerGitIntegrationTests.GitTestEnvironment.CreateAsync();
        await File.WriteAllTextAsync(Path.Combine(env.RepoPath, ".gitattributes"), "*.slow filter=slow\n");
        await File.WriteAllTextAsync(Path.Combine(env.RepoPath, "a.slow"), "slow\n");
        await WorktreeManagerGitIntegrationTests.GitTestEnvironment.RunGitAsync(env.RepoPath, "add", ".gitattributes", "a.slow");
        await WorktreeManagerGitIntegrationTests.GitTestEnvironment.RunGitAsync(env.RepoPath, "commit", "-m", "slow");
        // The filter waits for the test's signal using only shell builtins. The 5 s add budget kills it.
        using var hold = ShellHold.Create();
        await WorktreeManagerGitIntegrationTests.GitTestEnvironment.RunGitAsync(env.RepoPath, "config", "filter.slow.smudge", hold.ReadCommand + "; cat");
        var logger = new RecordingLogger<WorktreeManager>();
        var manager = new WorktreeManager(
            // 5 s, not 1: the add must get as far as writing its registration before the kill, even beside the
            // git lane's concurrent tests on a slow host. The filter cannot finish inside that budget.
            Options.Create(new GitSettings { WorktreeBasePath = env.WorktreeRoot, WorktreeAddTimeoutSeconds = 5 }),
            TimeProvider.System,
            logger);

        await Should.ThrowAsync<System.TimeoutException>(() => manager.CreateAsync(env.RepoPath, "task-deadbeef", "HEAD", default));

        var path = Path.Combine(env.WorktreeRoot, "card-task-deadbeef");
        File.ReadAllText(Path.Combine(InterruptedWorktreeCreation.AdminDirectory(path), "locked")).Trim().ShouldBe("initializing");
        logger.Entries.ShouldContain(e => e.Level == LogLevel.Warning
            && e.Message.Contains("left a locked registration; rollback skipped"), "rollback-skip-warned");
    }

    // A push into a local bare remote runs git-receive-pack through `sh -c`: a non-git child.
    [Test]
    public async Task WorktreeManager_raw_remove_cannot_use_local_ancestry_as_authority()
    {
        await WorktreeManagerGitIntegrationTests.GitTestEnvironment.SkipIfGitUnavailableAsync();
        var env = await WorktreeManagerGitIntegrationTests.GitTestEnvironment.CreateAsync();
        var remotePath = Path.Combine(env.TempRoot, "remote.git");

        try
        {
            Directory.CreateDirectory(remotePath);
            await WorktreeManagerGitIntegrationTests.GitTestEnvironment.RunGitAsync(remotePath, "init", "--bare");
            await WorktreeManagerGitIntegrationTests.GitTestEnvironment.RunGitAsync(env.RepoPath, "remote", "add", "origin", remotePath);
            var head = (await WorktreeManagerGitIntegrationTests.GitTestEnvironment.RunGitAsync(env.RepoPath, "rev-parse", "--abbrev-ref", "HEAD")).Trim();
            await WorktreeManagerGitIntegrationTests.GitTestEnvironment.RunGitAsync(env.RepoPath, "push", "-u", "origin", head);

            var manager = WorktreeManagerGitIntegrationTests.BuildManager(env.WorktreeRoot);
            var worktree = await manager.CreateAsync(env.RepoPath, "E03-010", "HEAD", CancellationToken.None);
            await File.WriteAllTextAsync(Path.Combine(worktree.Path, "feature.md"), "land me\n");
            await WorktreeManagerGitIntegrationTests.GitTestEnvironment.RunGitAsync(worktree.Path, "add", "feature.md");
            await WorktreeManagerGitIntegrationTests.GitTestEnvironment.RunGitAsync(worktree.Path, "commit", "-m", "feature");
            await WorktreeManagerGitIntegrationTests.GitTestEnvironment.RunGitAsync(worktree.Path, "push", "-u", "origin", worktree.Branch);

            await File.WriteAllTextAsync(Path.Combine(env.RepoPath, "README.md"), "base advanced\n");
            await WorktreeManagerGitIntegrationTests.GitTestEnvironment.RunGitAsync(env.RepoPath, "add", "README.md");
            await WorktreeManagerGitIntegrationTests.GitTestEnvironment.RunGitAsync(env.RepoPath, "commit", "-m", "advance");
            await WorktreeManagerGitIntegrationTests.GitTestEnvironment.RunGitAsync(worktree.Path, "rebase", head);
            await WorktreeManagerGitIntegrationTests.GitTestEnvironment.RunGitAsync(env.RepoPath, "merge", "--ff-only", worktree.Branch);

            var removal = await manager.TryRemoveAsync(
                env.RepoPath, worktree.Path, mergedInto: head, CancellationToken.None);

            removal.IsClean.ShouldBeFalse();
            removal.Residue.ShouldBe("typed_removal_authority_required");
            Directory.Exists(worktree.Path).ShouldBeTrue();
            (await WorktreeManagerGitIntegrationTests.GitTestEnvironment.RunGitAsync(env.RepoPath, "branch", "--list", worktree.Branch))
                .ShouldContain(worktree.Branch);
        }
        finally
        {
            env.Dispose();
        }
    }
}
