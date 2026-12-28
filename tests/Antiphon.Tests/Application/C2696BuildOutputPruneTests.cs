using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2696: the desktop tick deletes old git-ignored build output of finished trees and nothing else. Every case has
/// an eligible folder or tree that must go in the same world, so a phase that deletes nothing fails each of them.
/// Every tree is the fixture's own, under its temporary root.
/// </summary>
[Category("Integration")]
[ParallelLimiter<GitProcessSpawnLimit>]
[Timeout(90_000)]
public sealed class C2696BuildOutputPruneTests
{
    /// <summary>V-1.</summary>
    [Test]
    public async Task C2696_prunes_old_build_output_and_keeps_source_and_evidence()
    {
        await using var w = await BuildOutputPruneWorld.CreateAsync();
        var a = await w.AddTaskAsync(ageHours: 30);
        w.Seed(a, "obj/a.dll", "obj/deep/b.dll");
        string[] kept = [a.Id8 + ".txt", $".antiphon/task-{a.Id8}.md", ".antiphon/checkpoints/r1/builds/bin-x/a.dll"];
        w.Seed(a, kept[1], kept[2]);

        await w.TickAsync();

        await w.AssertPrunedAsync(a, "obj");
        foreach (var path in kept)
            w.Has(a, path).ShouldBeTrue(path + " is kept");
        (await w.ReadAsync(a.Path, "status", "--porcelain=v1", "--untracked-files=all")).ShouldBeEmpty("the source is unchanged");
        (await w.RegisteredAsync(a.Path)).ShouldBeTrue("the worktree stays registered");
        var run = (await w.PruneRunsAsync()).ShouldHaveSingleItem();
        run.Removed.ShouldBe(1);
        run.Preview.ShouldBeFalse();
        run.FinishedAt.ShouldNotBeNull();
        (await w.PruneRowsAsync(a)).ShouldHaveSingleItem().RunId.ShouldBe(run.Id);
        var log = w.PruneLog(run);
        log["Folders"].ShouldBe(1);
        log["Bytes"].ShouldBe(2L * BuildOutputPruneWorld.FileBytes);
    }

    /// <summary>V-2: an owner that may still need the tree keeps it, before any git process reaches it.</summary>
    [Test]
    [Arguments("working")]
    [Arguments("blocked")]
    [Arguments("land_pending")]
    [Arguments("recovery_source")]
    [Arguments("review_subject")]
    [Arguments("live_session")]
    [Arguments("path_shared")]
    [Arguments("reserved")]
    [Arguments("young_task")]
    [Arguments("active_release")]
    public async Task C2696_owner_facts_hold_the_tree(string owner)
    {
        await using var w = await BuildOutputPruneWorld.CreateAsync();
        var control = await w.AddTaskAsync(ageHours: 30);
        var sessionId = Guid.NewGuid();
        if (owner == "live_session")
        {
            await using var db = w.Db();
            db.AgentSessions.Add(new AgentSession
            {
                Id = sessionId, DefinitionName = "claude", AgentKind = AgentKind.ClaudeCode, Status = SessionStatus.Running,
                Cwd = Path.Combine(w.Fixture.Root, "elsewhere"), Cols = 80, Rows = 24,
                CreatedAt = w.Now, StartedAt = w.Now, LastSeenAt = w.Now,
            });
            await db.SaveChangesAsync();
        }
        var held = await w.AddTaskAsync(t =>
        {
            if (owner == "working") t.Status = AgentTaskStatus.Working;
            if (owner == "blocked") t.Status = AgentTaskStatus.Blocked;
            if (owner == "live_session") t.AgentSessionId = sessionId;
        }, ageHours: owner == "young_task" ? 23 : 30);
        await SeedOwnerAsync(w, held, owner);
        foreach (var task in new[] { control, held })
            w.Seed(task, "obj/a.dll", "obj/deep/b.dll");
        w.ClearTrace();

        await w.TickAsync();

        await w.AssertPrunedAsync(control, "obj");
        w.Has(held, "obj/a.dll").ShouldBeTrue();
        w.Has(held, "obj/deep/b.dll").ShouldBeTrue();
        w.AssertNoGit(held);
        (await w.PruneRowsAsync(held)).ShouldBeEmpty("a held owner writes no prune row");
    }

    private static async Task SeedOwnerAsync(DesktopLegacyWorld w, DesktopLegacyWorld.Handle held, string owner)
    {
        await using var scope = w.Host.Services.CreateAsyncScope();
        if (owner == "reserved")
            await scope.ServiceProvider.GetRequiredService<WorkspaceUseAdmission>().RequireConsumerAsync(
                new(WorkspaceReservationKey.For(held.Path, held.FullRef, w.Fixture.Repository), WorkspaceReservationKind.Launch, held.Id),
                CancellationToken.None);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (owner == "active_release")
        {
            var task = await db.AgentTasks.SingleAsync(t => t.Id == held.Id);
            await scope.ServiceProvider.GetRequiredService<TaskWorktreeRetirementService>().ReleaseAsync(held.Id,
                new ReleaseWorktreeRetirementRequest(task.ConcurrencyToken, (await w.ReadAsync(held.Path, "rev-parse", "HEAD")).Trim(),
                    null, true, "reviewed no further use"), new AgentTaskService.Caller(null, null, ""), CancellationToken.None);
        }
        if (owner is not ("path_shared" or "review_subject" or "land_pending" or "recovery_source"))
            return;
        var other = Guid.NewGuid();
        db.AgentTasks.Add(new AgentTask
        {
            Id = other, RootTaskId = other, Title = "C2696 other", Goal = "fixture", Kind = AgentTaskKind.Worker,
            Role = AgentTaskRole.Review, Workspace = WorkspaceMode.Worktree, ReplyTo = AgentTaskReplyTo.None,
            Status = owner is "path_shared" or "review_subject" ? AgentTaskStatus.Working : AgentTaskStatus.Succeeded,
            CreatedAt = w.Now, CompletedAt = w.Now,
            WorktreePath = owner == "path_shared" ? held.Path : null,
            ReviewSubjectTaskId = owner == "review_subject" ? held.Id : null,
        });
        await db.SaveChangesAsync();
        if (owner is "land_pending" or "recovery_source")
        {
            db.AgentTaskLandRequests.Add(new AgentTaskLandRequest
            {
                Id = Guid.NewGuid(), TaskId = owner == "land_pending" ? held.Id : other, IsPending = true,
                State = LandRequestState.Queued, ExpectedSourceSha = new string('a', 40), RequestedAt = w.Now,
                RecoverySourceTaskId = owner == "recovery_source" ? held.Id : null,
            });
            await db.SaveChangesAsync();
        }
    }

    /// <summary>V-3: one unsafe folder is kept whole; the eligible obj/ beside it still goes.</summary>
    [Test]
    [Arguments("young_entry", "held|folder_young")]
    [Arguments("link", "settled|folder_link")]
    [Arguments("secret_name", "settled|folder_protected")]
    [Arguments("nested_repo", "settled|nested_repository")]
    [Arguments("tracked_inside", "settled|pruned")]
    public async Task C2696_folder_checks_keep_the_folder(string shape, string cursor)
    {
        await using var w = await BuildOutputPruneWorld.CreateAsync();
        var a = await w.AddTaskAsync(ageHours: 30);
        w.Seed(a, "obj/a.dll");
        string[] kept;
        DirectoryLink? link = null;
        switch (shape)
        {
            case "young_entry":
                kept = ["bin/a.dll", "bin/deep/new.dll"];
                w.Seed(a, kept);
                File.SetLastWriteTimeUtc(Path.Combine(a.Path, kept[1]), w.Now);
                break;
            case "link":
                var outside = Directory.CreateDirectory(Path.Combine(w.Fixture.Root, "outside")).FullName;
                await File.WriteAllTextAsync(Path.Combine(outside, "sentinel.txt"), "outside\n");
                kept = ["node_modules/p/index.js"];
                w.Seed(a, kept);
                link = DirectoryLink.TryCreate(Path.Combine(a.Path, "node_modules", "linked"), outside).ShouldNotBeNull();
                w.Age(a, "node_modules");
                kept = [.. kept, "node_modules/linked/sentinel.txt"];
                break;
            case "secret_name":
                kept = ["bin/a.dll", "bin/credentials.json"];
                w.Seed(a, kept);
                break;
            case "nested_repo":
                kept = ["node_modules/p/index.js", "node_modules/p/.git/HEAD"];
                w.Seed(a, kept);
                break;
            default:
                kept = ["tools/bin/keep.txt", "tools/bin/x.dll"];
                w.Seed(a, kept);
                CommitIgnored(a.Path, kept[0]);
                break;
        }

        using var owned = link;

        await w.TickAsync();

        await w.AssertPrunedAsync(a, "obj");
        foreach (var path in kept)
            w.Has(a, path).ShouldBeTrue(path + " is kept");
        if (shape == "link")
            File.Exists(Path.Combine(w.Fixture.Root, "outside", "sentinel.txt")).ShouldBeTrue("the link's target is intact");
        (await w.PruneCursorAsync(a)).ShouldBe(cursor);
        var skipped = w.PruneLog((await w.PruneRunsAsync()).ShouldHaveSingleItem())["Skipped"];
        skipped.ShouldBe(shape == "tracked_inside" ? "none" : cursor.Split('|')[1] + "=1");
    }

    private static void CommitIgnored(string tree, string file)
    {
        using var repo = new LibGit2Sharp.Repository(tree);
        repo.Index.Add(file);
        repo.Index.Write();
        var signature = new LibGit2Sharp.Signature("C2696 Fixture", "fixture@example.invalid", DateTimeOffset.Now);
        repo.Commit("c2696 " + file, signature, signature, new LibGit2Sharp.CommitOptions());
    }

    [Test]
    public async Task C2839_a_folder_kept_for_a_mount_names_the_mount()
    {
        await using var w = await BuildOutputPruneWorld.CreateAsync();
        var a = await w.AddTaskAsync(ageHours: 30);
        w.Seed(a, "obj/a.dll");
        using var mount = TestMount.AttachOrSkip(w.Fixture.Root, "volume", Path.Combine(a.Path, "obj", "m"));
        File.SetLastWriteTimeUtc(mount.Kept, w.Now.AddHours(-30));
        foreach (var entry in Directory.GetDirectories(mount.Target)) Directory.SetLastWriteTimeUtc(entry, w.Now.AddHours(-30));
        w.Age(a, "obj/m");

        await w.TickAsync();

        (await w.PruneCursorAsync(a)).ShouldBe("held|folder_held");
        var log = (RecordingLogger<DesktopLegacyReleasePolicyService>)w.Host.Services
            .GetRequiredService<ILogger<DesktopLegacyReleasePolicyService>>();
        log.Entries.ShouldContain(e => e.Message.EndsWith($"kept=obj=folder_held (no_follow_mount: {mount.Target})"));
        File.ReadAllText(mount.Kept).ShouldBe("same");
    }

    /// <summary>V-4.</summary>
    [Test]
    public async Task C2696_kinds_bin_obj_bin_dash_node_modules_only()
    {
        await using var w = await BuildOutputPruneWorld.CreateAsync();
        var a = await w.AddTaskAsync(ageHours: 30);
        w.Seed(a, "server/bin/a.dll", "server/obj/a.dll", "tests/x/bin-cp1/a.dll", "client/node_modules/p/index.js",
            "client/dist/app.js", "logs/a.log");

        await w.TickAsync();

        await w.AssertPrunedAsync(a, "server/bin", "server/obj", "tests/x/bin-cp1", "client/node_modules");
        w.Has(a, "client/dist/app.js").ShouldBeTrue("dist is not a pruned kind");
        w.Has(a, "logs/a.log").ShouldBeTrue("logs are protected");
        w.PruneLog((await w.PruneRunsAsync()).ShouldHaveSingleItem())["Folders"].ShouldBe(4);
    }

    /// <summary>V-5: the switch, the dry run and the preview delete nothing; the next executing tick prunes.</summary>
    [Test]
    [Arguments("switch_off")]
    [Arguments("execute_off")]
    [Arguments("preview")]
    public async Task C2696_switch_execute_and_preview(string mode)
    {
        await using var w = await BuildOutputPruneWorld.CreateAsync(s =>
        {
            s.PruneBuildOutput = mode != "switch_off";
            s.Execute = mode != "execute_off";
        });
        var a = await w.AddTaskAsync(ageHours: 30);
        w.Seed(a, "obj/a.dll");

        await w.TickAsync(preview: mode == "preview");

        w.Has(a, "obj/a.dll").ShouldBeTrue("nothing is deleted");
        (await w.PruneCursorAsync(a)).ShouldBeNull("no cursor is written");
        if (mode == "preview")
        {
            var run = (await w.PruneRunsAsync()).ShouldHaveSingleItem();
            run.Preview.ShouldBeTrue();
            var row = (await w.PruneRowsAsync(a)).ShouldHaveSingleItem();
            (row.Outcome, row.ReasonCode).ShouldBe(("Preview", "would_prune"));
            w.PruneLog(run)["Bytes"].ShouldBe((long)BuildOutputPruneWorld.FileBytes);
        }
        else
            (await w.PruneRunsAsync()).ShouldBeEmpty("no prune run");

        w.Settings.Value.PruneBuildOutput = true;
        w.Settings.Value.Execute = true;
        await w.TickAsync();
        await w.AssertPrunedAsync(a, "obj");
    }

    /// <summary>V-6.</summary>
    [Test]
    public async Task C2696_settled_cursor_never_rewalks()
    {
        await using var w = await BuildOutputPruneWorld.CreateAsync();
        var a = await w.AddTaskAsync(ageHours: 30);
        w.Seed(a, "obj/a.dll");
        await w.TickAsync();
        await w.AssertPrunedAsync(a, "obj");
        (await w.PruneCursorAsync(a)).ShouldBe("settled|pruned");
        w.ClearTrace();
        w.Clock.Advance(TimeSpan.FromMinutes(31));

        await w.TickAsync();

        w.AssertNoGit(a);
        (await w.PruneRowsAsync(a)).Count.ShouldBe(1, "no new row");
        (await w.PruneRunsAsync()).Count.ShouldBe(1, "no prune run without a candidate");
    }
}
