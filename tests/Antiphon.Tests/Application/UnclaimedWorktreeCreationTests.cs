using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2829: the creation of a task's worktree was cut off and the task ended without a recorded path. The residue
/// sweep finds the folder by its creation record and removes it through the guarded removal, or holds it and says why.
/// Every repository is a fixture's own.
/// </summary>
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class UnclaimedWorktreeCreationTests
{
    [Test]
    public async Task Creation_killed_during_its_checkout_is_removed_with_its_branch()
    {
        await using var world = await World.CreateAsync();
        var kept = await world.CreateTreeAsync(await world.AddTaskAsync(AgentTaskStatus.Working, recorded: true));
        var task = await world.AddTaskAsync();
        // A real git, killed by the add timeout while a filter holds its checkout.
        await world.SeedSlowFileAsync();
        using (var hold = ShellHold.Create())
        {
            await world.ConfigAsync("filter.slow.smudge", hold.ReadCommand + "; cat");
            await Should.ThrowAsync<TimeoutException>(() => world.Manager(addTimeoutSeconds: 5)
                .CreateAsync(world.Repository, task.CardId, "master", task.Branch, default));
        }
        await world.ConfigAsync("filter.slow.smudge", "cat");
        File.ReadAllText(Path.Combine(InterruptedWorktreeCreation.AdminDirectory(task.Path), "locked")).Trim().ShouldBe("initializing");
        File.Exists(Path.Combine(task.Path, "z.slow")).ShouldBeFalse("the checkout is not complete");
        world.Settle();

        var row = await world.SweepAsync(task);

        (row.Outcome, row.ReasonCode).ShouldBe(("Removed", "removed"));
        (row.TaskId, row.DirectoryRemoved, row.RegistrationRemoved, row.BranchRemoved).ShouldBe((task.Id, true, true, true));
        await world.AssertGoneAsync(task);
        File.Exists(world.RecordFile(task.Path)).ShouldBeFalse("the creation record goes with the folder");
        Directory.Exists(kept.Path).ShouldBeTrue("another worktree is not touched");
        (await world.RegisteredAsync(kept.Path)).ShouldBeTrue();
        (await world.TipAsync(kept.Branch)).ShouldNotBeNull();
    }

    [Test]
    [Arguments("half-filled")]
    [Arguments("half-filled-after-index")]
    [Arguments("checkout-done-still-locked")]
    [Arguments("final-save-missing")]
    [Arguments("row-without-path")]
    [Arguments("branch-only")]
    public async Task Every_cut_off_point_without_work_is_removed(string cut)
    {
        await using var world = await World.CreateAsync();
        var task = await world.CreateTreeAsync(await world.AddTaskAsync());
        world.CutOff(task, cut);
        world.Settle();

        var row = await world.SweepAsync(task);

        (row.Outcome, row.ReasonCode).ShouldBe(("Removed", "removed"));
        await world.AssertGoneAsync(task);
        File.Exists(world.RecordFile(task.Path)).ShouldBeFalse();
    }

    [Test]
    [Arguments("untracked-file", "creation_files_changed")]
    [Arguments("ignored-file", "creation_files_changed")]
    [Arguments("cut-short-file", "creation_files_changed")]
    [Arguments("folder-is-a-link", "creation_folder_foreign")]
    [Arguments("other-lock", "registration_locked")]
    [Arguments("before-head", "creation_before_head")]
    [Arguments("folder-missing", "creation_folder_missing")]
    [Arguments("branch-moved", "creation_branch_moved")]
    [Arguments("commit-and-reset", "creation_has_work")]
    [Arguments("unfinished-merge", "creation_has_work")]
    [Arguments("start-only-here", "creation_start_only_here")]
    [Arguments("unlocked-file-deleted", "source_dirty")]
    [Arguments("unlocked-ignored-file", "ignored_content_preserved")]
    [Arguments("not-registered", "unregistered_directory")]
    [Arguments("branch-only-moved", "creation_branch_moved")]
    [Arguments("branch-only-with-log", "creation_has_work")]
    [Arguments("record-outside-root", "identity_unknown")]
    [Arguments("no-record", "identity_unknown")]
    public async Task Anything_that_could_be_work_stays_held(string shape, string reason)
    {
        await using var world = await World.CreateAsync();
        var task = await world.CreateTreeAsync(await world.AddTaskAsync(), shape == "start-only-here" ? await world.DetachedCommitAsync() : "master");
        await world.SpoilAsync(task, shape);
        world.Settle();
        var before = await world.SnapshotAsync(task);

        var row = await world.SweepAsync(task);

        row.ReasonCode.ShouldBe(reason);
        row.Outcome.ShouldNotBe("Removed");
        (row.DirectoryRemoved ?? false, row.RegistrationRemoved ?? false, row.BranchRemoved ?? false).ShouldBe((false, false, false));
        (await world.SnapshotAsync(task)).ShouldBe(before, "nothing is changed");
    }

    [Test]
    [Arguments("no-task", "creation_owner_unknown")]
    [Arguments("queued", "creation_owner_live")]
    [Arguments("working", "creation_owner_live")]
    [Arguments("just-ended", "creation_owner_settling")]
    [Arguments("record-just-written", "creation_owner_settling")]
    [Arguments("same-short-id", "creation_owner_ambiguous")]
    [Arguments("mutation", "creation_owner_special")]
    [Arguments("live-task-works-in-it", "creation_in_use")]
    public async Task A_possible_owner_keeps_the_folder(string owner, string reason)
    {
        await using var world = await World.CreateAsync();
        var task = await world.CreateTreeAsync(await world.AddTaskAsync());
        world.CutOff(task, "half-filled");
        if (owner != "record-just-written") world.Settle();
        await world.EditAsync(async db =>
        {
            var row = await db.AgentTasks.SingleAsync(t => t.Id == task.Id);
            switch (owner)
            {
                case "no-task": db.AgentTasks.Remove(row); break;
                case "queued": row.Status = AgentTaskStatus.Queued; row.CompletedAt = null; break;
                case "working": row.Status = AgentTaskStatus.Working; row.CompletedAt = null; break;
                case "just-ended": row.CompletedAt = world.Now.AddMinutes(-5); break;
                case "same-short-id":
                    db.AgentTasks.Add(World.Row(Guid.Parse(task.Id8 + Guid.NewGuid().ToString("D")[8..]), AgentTaskStatus.Canceled, world.Repository, world.Now.AddDays(-2)));
                    break;
                case "mutation": row.Role = AgentTaskRole.Mutation; break;
                case "live-task-works-in-it":
                    var other = World.Row(Guid.NewGuid(), AgentTaskStatus.Working, world.Repository, world.Now);
                    other.WorkingDirectory = Path.Combine(task.Path, "sub");
                    db.AgentTasks.Add(other);
                    break;
            }
        });
        var before = await world.SnapshotAsync(task);

        var result = await world.SweepAsync(task);

        (result.Outcome, result.ReasonCode).ShouldBe(("Held", reason));
        (await world.SnapshotAsync(task)).ShouldBe(before);
    }

    [Test]
    [Arguments(true, true)]
    [Arguments(false, false)]
    public async Task Preview_and_a_switched_off_sweep_change_nothing(bool preview, bool execute)
    {
        await using var world = await World.CreateAsync();
        var task = await world.CreateTreeAsync(await world.AddTaskAsync());
        world.CutOff(task, "half-filled");
        world.Settle();
        world.Residue.Execute = execute;
        var before = await world.SnapshotAsync(task);

        var row = await world.SweepAsync(task, preview);

        (row.Outcome, row.ReasonCode, row.TaskId).ShouldBe(("Held", "creation_unclaimed", task.Id));
        (await world.SnapshotAsync(task)).ShouldBe(before);
    }

    [Test]
    public async Task Running_creation_keeps_its_folder()
    {
        await using var world = await World.CreateAsync();
        // The task was canceled long ago, and its slow checkout still runs in another server.
        var task = await world.AddTaskAsync();
        await world.SeedSlowFileAsync();
        using var hold = ShellHold.Create();
        await world.ConfigAsync("filter.slow.smudge", hold.ReadCommand + "; cat");
        var creation = Task.Run(() => world.Manager(addTimeoutSeconds: 120)
            .CreateAsync(world.Repository, task.CardId, "master", task.Branch, default));
        await world.WaitAsync(() => File.Exists(Path.Combine(task.Path, "keep.txt")), creation);
        world.Settle();

        var row = await world.SweepAsync(task);

        (row.Outcome, row.ReasonCode).ShouldBe(("Deferred", "repository_busy"));
        hold.Release();
        var created = await creation;
        (await world.ReadAsync(created.Path, "status", "--porcelain")).ShouldBeEmpty("the creation ends undisturbed");
        File.Exists(Path.Combine(created.Path, "z.slow")).ShouldBeTrue();
    }

    [Test]
    public async Task Git_that_outlived_its_server_keeps_its_folder_until_it_ends()
    {
        await using var world = await World.CreateAsync();
        await world.SeedSlowFileAsync();
        await world.ConfigAsync("filter.slow.smudge", "cat");
        var task = await world.CreateTreeAsync(await world.AddTaskAsync());
        world.CutOff(task, "branch-only");
        world.Settle();
        using var hold = ShellHold.Create();
        await world.ConfigAsync("filter.slow.smudge", hold.ReadCommand + "; cat");
        var start = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = world.Repository, UseShellExecute = false };
        foreach (var argument in new[] { "worktree", "add", "--quiet", task.Path, task.Branch }) start.ArgumentList.Add(argument);
        // The server wrote this entry and stopped: its lease is free, its git goes on.
        var journal = await RepositoryChildJournal.BeginGitAsync(world.Repository, null, start, null, default);
        using var git = System.Diagnostics.Process.Start(start)!;
        try
        {
            await journal!.StartedAsync(git, default);
            await world.WaitAsync(() => File.Exists(Path.Combine(task.Path, "sub", "deep.txt")), git.WaitForExitAsync());
            journal.Dispose();

            var row = await world.SweepAsync(task);

            (row.Outcome, row.ReasonCode).ShouldBe(("Deferred", "repository_busy"));
            File.Exists(Path.Combine(task.Path, "keep.txt")).ShouldBeTrue();
        }
        finally
        {
            git.Kill(entireProcessTree: true);
            await git.WaitForExitAsync();
        }
        await world.ConfigAsync("filter.slow.smudge", "cat");
        var after = await world.SweepAsync(task);
        if (OperatingSystem.IsLinux()) await world.AssertGoneAsync(task);
        // Elsewhere the entry of a dead git blocks the lease until recover-repository-children takes it away.
        else after.ReasonCode.ShouldBe("repository_busy");
    }

    [Test]
    [Arguments("before-the-check")]
    [Arguments("during-the-inspection")]
    [Arguments("before-the-move")]
    public async Task Task_that_takes_the_folder_during_the_removal_keeps_it(string moment)
    {
        await using var world = await World.CreateAsync();
        var task = await world.CreateTreeAsync(await world.AddTaskAsync());
        world.CutOff(task, "final-save-missing");
        world.Settle();
        var statuses = 0;
        var taken = false;
        world.Desktop.Fixture.Git.BeforeCommand = async (_, arguments) =>
        {
            var command = DesktopLegacyWorld.Subcommand(arguments);
            if (command == "status") statuses++;
            if (taken || !(moment switch
                {
                    "before-the-check" => true,
                    "during-the-inspection" => statuses == 1,
                    _ => statuses == 2 && command == "ls-tree",
                })) return null;
            taken = true;
            await world.EditAsync(async db =>
            {
                var row = await db.AgentTasks.SingleAsync(t => t.Id == task.Id);
                row.Status = AgentTaskStatus.Working;
                row.CompletedAt = null;
                row.WorktreePath = task.Path;
                row.WorktreeBranch = task.Branch;
            });
            return null;
        };

        var result = await world.SweepAsync(task);

        taken.ShouldBeTrue("the task took the folder in the middle");
        result.Outcome.ShouldBe("Refused");
        result.ReasonCode.ShouldBe("creation_claimed");
        (await world.ReadAsync(task.Path, "status", "--porcelain")).ShouldBeEmpty();
        (await world.RegisteredAsync(task.Path)).ShouldBeTrue();
        (await world.TipAsync(task.Branch)).ShouldNotBeNull();
    }

    [Test]
    public async Task Folder_that_cannot_be_moved_stays_and_a_later_run_removes_it()
    {
        // What Windows answers while a program holds a file of the folder.
        var blocked = true;
        await using var world = await World.CreateAsync(services => services.AddSingleton(provider => new GuardedWorktreeRemoval(
            provider.GetRequiredService<ILandingGit>(), provider.GetRequiredService<IRepositoryMutationLease>(),
            provider.GetRequiredService<IWorktreeRemovalEvidence>(), ignored: provider.GetRequiredService<WorktreeIgnoredContentGate>())
        {
            Renames = WorktreeRenames.System with
            {
                MoveDirectory = (from, to) =>
                {
                    if (blocked) throw new IOException("another process uses the folder", unchecked((int)0x80070020));
                    Directory.Move(from, to);
                },
            },
        }));
        var task = await world.CreateTreeAsync(await world.AddTaskAsync());
        world.CutOff(task, "half-filled");
        world.Settle();

        var first = await world.SweepAsync(task);
        (first.Outcome, first.ReasonCode).ShouldBe(("Refused", "worktree_remove_failed"));
        Directory.Exists(task.Path).ShouldBeTrue();
        (await world.TipAsync(task.Branch)).ShouldNotBeNull();
        blocked = false;
        (await world.SweepAsync(task)).ReasonCode.ShouldBe("cooldown", "a refused folder does not use up the next run's actions");
        world.Desktop.Clock.Advance(TimeSpan.FromHours(25));

        (await world.SweepAsync(task)).Outcome.ShouldBe("Removed");
        await world.AssertGoneAsync(task);
    }

    [Test]
    [Arguments("folder-set-aside")]
    [Arguments("registration-dropped")]
    public async Task Removal_that_was_stopped_is_finished_by_a_later_run(string cut)
    {
        await using var world = await World.CreateAsync();
        var task = await world.CreateTreeAsync(await world.AddTaskAsync());
        world.CutOff(task, "half-filled");
        world.Settle();
        Func<string, Task> stop = _ => throw new InvalidOperationException("server stops here");
        if (cut == "folder-set-aside") world.Desktop.Fixture.Git.BeforeUnregister = stop;
        else world.Desktop.Fixture.Git.AfterUnregister = stop;
        (await world.SweepAsync(task)).Outcome.ShouldNotBe("Removed");
        world.Desktop.Fixture.Git.BeforeUnregister = world.Desktop.Fixture.Git.AfterUnregister = null;
        world.Desktop.Clock.Advance(TimeSpan.FromHours(25));

        (await world.SweepAsync(task)).Outcome.ShouldBe("Removed");

        await world.AssertGoneAsync(task);
        Directory.Exists(WorktreeSetAside.SetAsidePath(task.Path)).ShouldBeFalse();
    }

    private sealed record Creation(Guid Id, string Id8, string Path, string Branch)
    {
        public string CardId => "task-" + Id8;
    }

    private sealed class World : IAsyncDisposable
    {
        private readonly HashSet<Guid> _runs = [];
        private DirectoryLink? _link;

        public DesktopLegacyWorld Desktop { get; private set; } = null!;
        public WorktreeResidueSettings Residue { get; } = new() { Execute = true };
        public string Repository => Desktop.Fixture.Repository;
        public DateTime Now => Desktop.Now;

        public static async Task<World> CreateAsync(Action<IServiceCollection>? configure = null)
        {
            var world = new World();
            world.Desktop = await DesktopLegacyWorld.CreateAsync(configure: services =>
            {
                services.AddSingleton(Options.Create(world.Residue));
                services.AddScoped<IWorktreeResidueSweepStore, WorktreeResidueSweepStore>();
                services.AddScoped<WorktreeResidueSweepService>();
                configure?.Invoke(services);
            });
            Directory.CreateDirectory(Path.Combine(world.Repository, "sub"));
            await File.WriteAllTextAsync(Path.Combine(world.Repository, "sub", "deep.txt"), "deep\n");
            await File.WriteAllTextAsync(Path.Combine(world.Repository, "big.txt"), string.Concat(Enumerable.Repeat("line\n", 2000)));
            await world.CommitAsync("sub/deep.txt", "big.txt");
            return world;
        }

        public WorktreeManager Manager(int addTimeoutSeconds = 0)
        {
            var settings = new GitSettings { WorktreeBasePath = Desktop.Root };
            if (addTimeoutSeconds > 0) settings.WorktreeAddTimeoutSeconds = addTimeoutSeconds;
            return new(Options.Create(settings), Desktop.Clock, NullLogger<WorktreeManager>.Instance);
        }

        public static AgentTask Row(Guid id, AgentTaskStatus status, string repository, DateTime ended) => new()
        {
            Id = id, RootTaskId = id, Title = "C2829", Goal = "fixture", Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Plan,
            Workspace = WorkspaceMode.Worktree, WorkingDirectory = repository, MergeTargetRef = "master", Status = status,
            ReplyTo = AgentTaskReplyTo.None, CreatedAt = ended.AddHours(-1),
            CompletedAt = status is AgentTaskStatus.Canceled or AgentTaskStatus.Failed or AgentTaskStatus.Succeeded ? ended : null,
        };

        /// <summary>A task that ended two days ago without a recorded folder or branch.</summary>
        public async Task<Creation> AddTaskAsync(AgentTaskStatus status = AgentTaskStatus.Canceled, bool recorded = false)
        {
            var id = Guid.NewGuid();
            var id8 = id.ToString("N")[..8];
            var creation = new Creation(id, id8, Path.Combine(Desktop.Root, "card-task-" + id8), "feat/card-task-" + id8);
            await EditAsync(db =>
            {
                var row = Row(id, status, Repository, Now.AddDays(-2));
                if (recorded) (row.RepoPath, row.WorktreePath, row.WorktreeBranch) = (Repository, creation.Path, creation.Branch);
                db.AgentTasks.Add(row);
                return Task.CompletedTask;
            });
            return creation;
        }

        public async Task<Creation> CreateTreeAsync(Creation task, string from = "master")
        {
            await Manager().CreateAsync(Repository, task.CardId, from, task.Branch, default);
            return task;
        }

        /// <summary>More than the settling time goes by after the creation.</summary>
        public void Settle() => Desktop.Clock.Advance(TimeSpan.FromHours(3));

        /// <summary>What each cut-off point leaves, as a killed git 2.54 was seen to leave it.</summary>
        public void CutOff(Creation task, string cut)
        {
            if (cut == "row-without-path") return;
            if (cut == "final-save-missing")
            {
                InterruptedWorktreeCreation.DiedBeforeFinalSave(Desktop.Root, task.Path);
                return;
            }
            if (cut == "branch-only")
            {
                InterruptedWorktreeCreation.DiedBeforeRegistration(Desktop.Root, task.Path);
                return;
            }
            var admin = InterruptedWorktreeCreation.DiedBeforeFinalSave(Desktop.Root, task.Path);
            File.WriteAllText(Path.Combine(admin, "locked"), "initializing");
            if (cut == "checkout-done-still-locked") return;
            File.Delete(Path.Combine(task.Path, "keep.txt"));
            Directory.Delete(Path.Combine(task.Path, "sub"), recursive: true);
            if (cut == "half-filled-after-index") return;
            cut.ShouldBe("half-filled");
            File.Delete(Path.Combine(admin, "index"));
            File.WriteAllText(Path.Combine(admin, "index.lock"), "");
        }

        public async Task SpoilAsync(Creation task, string shape)
        {
            string Admin() => InterruptedWorktreeCreation.AdminDirectory(task.Path);
            void Edit(Action<System.Text.Json.Nodes.JsonObject> edit) => InterruptedWorktreeCreation.EditRecord(Desktop.Root, task.Path, edit);
            switch (shape)
            {
                case "untracked-file":
                    CutOff(task, "half-filled");
                    await File.WriteAllTextAsync(Path.Combine(task.Path, "note.txt"), "mine\n");
                    break;
                case "ignored-file":
                    CutOff(task, "half-filled");
                    Directory.CreateDirectory(Path.Combine(task.Path, "obj"));
                    await File.WriteAllTextAsync(Path.Combine(task.Path, "obj", "note.txt"), "mine\n");
                    break;
                case "cut-short-file":
                    CutOff(task, "half-filled");
                    await File.WriteAllTextAsync(Path.Combine(task.Path, "big.txt"), "line\n");
                    break;
                case "folder-is-a-link":
                    CutOff(task, "half-filled");
                    var elsewhere = Path.Combine(Desktop.Fixture.Root, "elsewhere");
                    Directory.Move(task.Path, elsewhere);
                    _link = DirectoryLink.TryCreate(task.Path, elsewhere).ShouldNotBeNull();
                    break;
                case "other-lock":
                    CutOff(task, "half-filled");
                    await File.WriteAllTextAsync(Path.Combine(Admin(), "locked"), "operator hold");
                    break;
                case "before-head":
                    CutOff(task, "half-filled");
                    File.Delete(Path.Combine(Admin(), "HEAD"));
                    break;
                case "folder-missing":
                    CutOff(task, "half-filled");
                    Directory.Delete(task.Path, recursive: true);
                    break;
                case "branch-moved":
                    CutOff(task, "half-filled");
                    await RequiredAsync(Repository, "update-ref", "refs/heads/" + task.Branch, await DetachedCommitAsync());
                    break;
                case "commit-and-reset":
                    var start = (await TipAsync(task.Branch))!;
                    await RequiredAsync(task.Path, "reset", "--hard", await DetachedCommitAsync());
                    await RequiredAsync(task.Path, "reset", "--hard", start);
                    CutOff(task, "final-save-missing");
                    break;
                case "unfinished-merge":
                    CutOff(task, "final-save-missing");
                    await File.WriteAllTextAsync(Path.Combine(Admin(), "MERGE_HEAD"), await TipAsync("master") + "\n");
                    break;
                case "start-only-here":
                    CutOff(task, "half-filled");
                    break;
                case "unlocked-file-deleted":
                    CutOff(task, "final-save-missing");
                    File.Delete(Path.Combine(task.Path, "keep.txt"));
                    break;
                case "unlocked-ignored-file":
                    await File.WriteAllTextAsync(Path.Combine(Repository, ".git", "info", "exclude"), "private.txt\n");
                    await File.WriteAllTextAsync(Path.Combine(task.Path, "private.txt"), "mine\n");
                    break;
                case "not-registered":
                    CutOff(task, "final-save-missing");
                    Directory.Delete(Admin(), recursive: true);
                    break;
                case "branch-only-moved":
                    CutOff(task, "branch-only");
                    await RequiredAsync(Repository, "update-ref", "refs/heads/" + task.Branch, await DetachedCommitAsync());
                    break;
                case "branch-only-with-log":
                    CutOff(task, "branch-only");
                    var tip = (await TipAsync(task.Branch))!;
                    await RequiredAsync(Repository, "update-ref", "refs/heads/" + task.Branch, await DetachedCommitAsync());
                    await RequiredAsync(Repository, "update-ref", "refs/heads/" + task.Branch, tip);
                    break;
                case "record-outside-root":
                    CutOff(task, "half-filled");
                    Edit(node => node["path"] = Path.Combine(Desktop.Fixture.Root, "outside", Path.GetFileName(task.Path)));
                    break;
                case "no-record":
                    CutOff(task, "half-filled");
                    File.Delete(RecordFile(task.Path));
                    break;
                default: throw new ArgumentOutOfRangeException(nameof(shape), shape, null);
            }
        }

        /// <summary>A commit after master that no ref names.</summary>
        public async Task<string> DetachedCommitAsync() =>
            (await RequiredAsync(Repository, "commit-tree", "-p", "master", "-m", "only here", "master^{tree}")).Trim();

        public async Task SeedSlowFileAsync()
        {
            await File.WriteAllTextAsync(Path.Combine(Repository, ".gitattributes"), "*.slow filter=slow\n");
            await File.WriteAllTextAsync(Path.Combine(Repository, "z.slow"), "slow\n");
            await CommitAsync(".gitattributes", "z.slow");
        }

        public Task ConfigAsync(string name, string value) => RequiredAsync(Repository, "config", name, value);

        private async Task CommitAsync(params string[] files)
        {
            await RequiredAsync(Repository, ["add", "--", .. files]);
            await RequiredAsync(Repository, "commit", "-m", "C2829 " + files[0]);
        }

        private Task<string> RequiredAsync(string directory, params string[] arguments) => Desktop.Fixture.RequiredAsync(directory, arguments);

        public Task<string> ReadAsync(string directory, params string[] arguments) => Desktop.ReadAsync(directory, arguments);

        public Task<bool> RegisteredAsync(string path) => Desktop.RegisteredAsync(path);

        public async Task<string?> TipAsync(string branch) =>
            (await ReadAsync(Repository, "for-each-ref", "--format=%(objectname)", "refs/heads/" + branch)).Trim() is { Length: > 0 } tip ? tip : null;

        public string RecordFile(string path) => Directory
            .EnumerateFiles(Path.Combine(Desktop.Root, ".antiphon", "worktrees"), "*.json")
            .SingleOrDefault(file => File.ReadAllText(file).Contains(Path.GetFileName(path), StringComparison.Ordinal)) ?? "(none)";

        /// <summary>Every file of the folder and of its registration, the record, the lock and the branch.</summary>
        public async Task<string> SnapshotAsync(Creation task)
        {
            var admin = Path.Combine(Repository, ".git", "worktrees", Path.GetFileName(task.Path));
            var record = RecordFile(task.Path);
            var files = new[] { task.Path, admin }.Where(Directory.Exists)
                .SelectMany(root => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                .Append(record).Where(File.Exists).Order(StringComparer.Ordinal)
                .Select(file => file + ":" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file))));
            return await TipAsync(task.Branch) + "\n" + string.Join('\n', files);
        }

        public async Task AssertGoneAsync(Creation task)
        {
            Path.Exists(task.Path).ShouldBeFalse("the folder is gone");
            (await RegisteredAsync(task.Path)).ShouldBeFalse("the registration is gone");
            (await TipAsync(task.Branch)).ShouldBeNull("the branch is gone");
        }

        public async Task EditAsync(Func<AppDbContext, Task> edit)
        {
            await using var db = Desktop.Db();
            await edit(db);
            await db.SaveChangesAsync();
        }

        public async Task WaitAsync(Func<bool> reached, Task running)
        {
            var until = DateTime.UtcNow.AddSeconds(60);
            while (!reached())
            {
                if (running.IsCompleted) await running;
                running.IsCompleted.ShouldBeFalse("the creation ended before the expected point");
                DateTime.UtcNow.ShouldBeLessThan(until);
                await Task.Delay(20);
            }
        }

        /// <summary>One run of the sweep; the one row of this creation's folder.</summary>
        public async Task<WorktreeResidueRunCandidate> SweepAsync(Creation task, bool preview = false)
        {
            await using (var scope = Desktop.Host.Services.CreateAsyncScope())
            {
                var sweep = scope.ServiceProvider.GetRequiredService<WorktreeResidueSweepService>();
                if (preview) await sweep.PreviewAsync(null, null, default);
                else await sweep.RunAsync(default);
            }
            await using var db = Desktop.Db();
            var run = (await db.WorktreeResidueRuns.AsNoTracking().ToListAsync()).Single(r => _runs.Add(r.Id));
            var rows = await db.WorktreeResidueRunCandidates.AsNoTracking().Where(c => c.RunId == run.Id).ToListAsync();
            return rows.Single(r => r.Lane == "Inventory" && r.Branch == task.Branch);
        }

        public ValueTask DisposeAsync()
        {
            _link?.Dispose();
            return Desktop.DisposeAsync();
        }
    }
}
