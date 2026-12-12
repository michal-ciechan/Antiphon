using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>
/// GitHub #236: the change tables (ChangeLinks, one row per PR; ChangeFixes, with finding ids and failed checks as arrays) are applied,
/// and <see cref="ChangeStore"/> detects the agent task on a branch, keeps an opened link's task when a detection comes later,
/// finds each linked PR's latest run, and tells whether the repo rule already fixed a round or a head. <c>Down</c> is read, not run.
/// </summary>
[Category("Integration")]
public sealed class ChangeSchemaTests
{
    private static readonly DateTime Now = DateTime.Parse("2026-12-12T10:00:00Z").ToUniversalTime();

    [Test]
    public async Task Change_schema_round_trips_links_detection_latest_runs_and_fixes()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain(id => id.EndsWith("_AddChangeLinksAndFixes", StringComparison.Ordinal));

        var columns = await db.Database.SqlQueryRaw<string>("""
            SELECT table_name || ':' || column_name || ':' || udt_name || ':' || is_nullable AS "Value"
            FROM information_schema.columns
            WHERE table_schema = current_schema() AND table_name IN ('ChangeLinks', 'ChangeFixes')
            """).ToListAsync();
        columns.ShouldContain("ChangeLinks:PrNumber:int4:NO");
        columns.ShouldContain("ChangeLinks:AgentTaskId:uuid:YES");
        columns.ShouldContain("ChangeLinks:OwnerLogin:varchar:YES");
        columns.ShouldContain("ChangeFixes:FindingIds:_uuid:NO");
        columns.ShouldContain("ChangeFixes:FailedChecks:_text:NO");
        columns.ShouldContain("ChangeFixes:Automatic:bool:NO");

        // An agent task built the branch; a later task on the same branch is the one detected.
        var older = NewTask("older", "antiphon/lease", "alice", Now.AddHours(-2));
        var newer = NewTask("newer", "antiphon/lease", null, Now.AddHours(-1));
        (older.Workspace, older.RepoPath) = (WorkspaceMode.Worktree, "C:/repo");
        db.AgentTasks.AddRange(older, newer);
        await db.SaveChangesAsync();
        var store = new ChangeStore(db);
        var builder = await store.DetectBuilderAsync("antiphon/lease", default);
        (builder!.TaskId, builder.OwnerLogin).ShouldBe((newer.Id, null));
        (await store.DetectBuilderAsync("feature/unknown", default)).ShouldBeNull();

        // The link a card's PR endpoint opened keeps its task and owner when a detection arrives later; the head ref follows.
        var opened = await store.UpsertLinkAsync(new ChangeLinkDraft(ReviewHost.GitHub, "acme/widgets", 7, "antiphon/lease", "u", older.Id, null, "alice",
            ChangeLink.SourceOpened), Now, default);
        var detected = await store.UpsertLinkAsync(new ChangeLinkDraft(ReviewHost.GitHub, "acme/widgets", 7, "antiphon/lease-2", null, newer.Id, null, "bob",
            ChangeLink.SourceDetected), Now.AddMinutes(1), default);
        (detected.Id, detected.AgentTaskId, detected.OwnerLogin, detected.Source, detected.HeadRef, detected.Url).ShouldBe(
            (opened.Id, older.Id, "alice", ChangeLink.SourceOpened, "antiphon/lease-2", "u"));
        (await store.LinksAsync("ALICE", null, null, 10, default)).ShouldHaveSingleItem().PrNumber.ShouldBe(7);
        (await store.LinksAsync(null, older.Id, null, 10, default)).ShouldHaveSingleItem();

        // The sweep's candidates: a reviewed PR on an agent branch without a link; a linked one and a person's branch are not.
        var first = Run("acme/widgets", 7, "antiphon/lease", Now.AddHours(-3));
        var latest = Run("acme/widgets", 7, "antiphon/lease", Now.AddHours(-1));
        var unlinked = Run("acme/widgets", 8, "antiphon/lease", Now.AddMinutes(-30));
        var personal = Run("acme/widgets", 9, "feature/by-hand", Now.AddMinutes(-20));
        db.ReviewRuns.AddRange(first, latest, unlinked, personal);
        await db.SaveChangesAsync();
        (await store.UnlinkedAgentPullRequestsAsync(Now.AddDays(-1), 10, default)).Select(d => d.PrNumber).ShouldBe([8]);
        (await store.LatestRunsAsync([detected], default)).ShouldHaveSingleItem().RunId.ShouldBe(latest.Id);

        var fix = new ChangeFix
        {
            Id = Guid.NewGuid(), RunId = latest.Id, Repo = "acme/widgets", PrNumber = 7, Round = 2, HeadSha = "head7", FindingIds = [Guid.NewGuid()],
            FailedChecks = ["build", "lint"], StartedBy = "auto-fix", Automatic = true, Reason = "Repo rule", AgentTaskId = newer.Id,
            Mode = ChangeFix.ModeResumed, CreatedAt = Now,
        };
        await store.AddFixAsync(fix, default);
        var read = (await store.FixesAsync(latest.Id, default)).ShouldHaveSingleItem();
        read.FailedChecks.ShouldBe(["build", "lint"]);
        read.FindingIds.ShouldBe(fix.FindingIds);
        // No agent row: a Shared task continues in its own directory, a Worktree task from its repository.
        (await store.FollowUpAsync(newer.Id, default)).ShouldBe(new ChangeFollowUp("C:/w", WorkspaceMode.Shared));
        (await store.FollowUpAsync(older.Id, default)).ShouldBe(new ChangeFollowUp("C:/repo", WorkspaceMode.Worktree));
        (await store.FollowUpAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.AutomaticFixExistsAsync(latest.Id, 2, null, default)).ShouldBeTrue();
        (await store.AutomaticFixExistsAsync(latest.Id, 3, null, default)).ShouldBeFalse();
        (await store.AutomaticFixExistsAsync(latest.Id, null, "head7", default)).ShouldBeTrue();
        (await store.AutomaticFixExistsAsync(latest.Id, null, "head8", default)).ShouldBeFalse();
        (await store.LatestFixesAsync([latest.Id, first.Id], default)).Keys.ShouldBe([latest.Id]);
        (await store.TasksAsync([newer.Id], default))[newer.Id].Title.ShouldBe("newer");

        var assembly = db.GetService<IMigrationsAssembly>();
        var id = assembly.Migrations.Keys.Single(key => key.EndsWith("_AddChangeLinksAndFixes", StringComparison.Ordinal));
        var down = assembly.CreateMigration(assembly.Migrations[id], db.Database.ProviderName!).DownOperations;
        down.OfType<DropTableOperation>().Select(o => o.Name).Order().ShouldBe(["ChangeFixes", "ChangeLinks"]);
    }

    private static AgentTask NewTask(string title, string branch, string? owner, DateTime at)
    {
        var task = new AgentTask
        {
            Id = Guid.NewGuid(), Title = title, Goal = title, WorkingDirectory = "C:/w", Status = AgentTaskStatus.Succeeded, WorktreeBranch = branch,
            OwnerLogin = owner, CreatedAt = at,
        };
        task.RootTaskId = task.Id;
        return task;
    }

    private static ReviewRun Run(string repo, int number, string headRef, DateTime at) => new()
    {
        Subject = new ReviewSubject
        {
            Host = ReviewHost.GitHub, Repo = repo, PrNumber = number, Title = $"PR {number}", AuthorLogin = "carol", HeadRef = headRef, CreatedAt = at,
        },
        Status = ReviewRunStatus.AwaitingFixes,
        Stage = ReviewStage.AwaitingFixes,
        StartedAt = at,
        UpdatedAt = at,
    };
}
