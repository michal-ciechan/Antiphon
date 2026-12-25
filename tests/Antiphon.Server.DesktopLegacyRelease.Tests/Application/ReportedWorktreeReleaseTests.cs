using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[ParallelLimiter<GitProcessSpawnLimit>]
[Timeout(90_000)] // Same Git graph and budget as C0824DesktopLegacyReleasePolicyTests.
public sealed class ReportedWorktreeReleaseTests
{
    private static Task<DesktopLegacyWorld> WorldAsync(bool activate = true) => DesktopLegacyWorld.CreateAsync(settings =>
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "Antiphon.sln"))) root = root.Parent!;
        new ConfigurationBuilder().AddJsonFile(Path.Combine(root.FullName, "server", "appsettings.json")).Build()
            .GetRequiredSection(WorktreeLegacyReleaseSettings.SectionName).Bind(settings);
        if (activate) settings.ExecuteNonCodeRetention = true;
        settings.PauseBetweenSeconds = 0;
        settings.PruneBuildOutput = false;
    }, configure: DesktopDisk.Configure);

    [Test]
    public async Task Shipped_settings_rotate_report_only_rows_but_keep_the_legacy_release_running()
    {
        await using var w = await WorldAsync(activate: false);
        var old = await w.AddTaskAsync(ageHours: 47.5);
        (await w.RowAsync((await w.TickAsync()).RunId, old)).ReasonCode.ShouldBe("land_pending");
        w.Clock.Advance(TimeSpan.FromMinutes(30));
        var first = await w.AddTaskAsync(t => t.Role = AgentTaskRole.Review, "base-only", ageHours: 14);
        var second = await w.AddTaskAsync(shape: "base-only", ageHours: 13);
        var origin = await w.OriginRefsAsync();
        w.Settings.Value.MaxReleasesPerTick = 2;
        var tick = await w.TickAsync();
        (await w.RowAsync(tick.RunId, first)).ReasonCode.ShouldBe("would_release");
        (await w.CheckCursorAsync(first)).ShouldNotBeNull().LastOutcomeKey.ShouldEndWith("|would_release");
        (await w.RowAsync(tick.RunId, second)).ReasonCode.ShouldBe("over_cap");
        (tick.Filed, tick.Retired).ShouldBe((1, 1));
        await w.AssertRetiredAsync(old, origin);

        w.Settings.Value.MaxReleasesPerTick = 1;
        w.Clock.Advance(TimeSpan.FromHours(1));
        var next = await w.TickAsync();
        (await w.RowAsync(next.RunId, second)).ReasonCode.ShouldBe("would_release");
        (next.Filed, next.Retired).ShouldBe((0, 0));
        foreach (var task in new[] { first, second })
        {
            Directory.Exists(task.Path).ShouldBeTrue();
            (await w.ReleasesAsync(task)).ShouldBeEmpty();
        }
    }

    [Test]
    [Arguments("release-after")]
    [Arguments("intent-after")]
    public async Task Turning_off_early_execution_stops_a_filed_release_until_resumed(string cut, CancellationToken ct)
    {
        await using var w = await WorldAsync();
        var task = await w.AddTaskAsync(shape: "base-only", ageHours: 13);
        var origin = await w.OriginRefsAsync();
        w.Host.RetirementCut.Cut = cut;
        w.Host.RetirementCut.Pause = () =>
        {
            // PauseOnCommit can survive clearing the cut name. Disarm the callback itself.
            w.Host.RetirementCut.Pause = null;
            w.Settings.Value.ExecuteNonCodeRetention = false;
            return Task.CompletedTask;
        };

        var tick = await w.TickAsync();
        (tick.Filed, tick.Retired).ShouldBe((1, 0));
        (await w.RowAsync(tick.RunId, task)).ReasonCode.ShouldBe(TaskWorktreeRetirementService.LegacyReleaseExecuteOff);
        (await w.RetryCursorAsync(task)).ShouldBeNull();
        var release = (await w.ReleasesAsync(task)).Single();
        await using var scope = w.Host.Services.CreateAsyncScope();
        var retirement = scope.ServiceProvider.GetRequiredService<TaskWorktreeRetirementService>();
        (await retirement.TryRetireAsync(release, null, ct)).Residue.ShouldBe(TaskWorktreeRetirementService.LegacyReleaseExecuteOff);
        Directory.Exists(task.Path).ShouldBeTrue();

        w.Settings.Value.ExecuteNonCodeRetention = true;
        var resumed = await w.TickAsync();
        (await w.RowAsync(resumed.RunId, task)).Outcome.ShouldBe(nameof(WorktreeResidueCandidateOutcome.Removed));
        await AssertRemovedAsync(w, task, resumed, origin);
    }

    [Test]
    public async Task Only_the_four_report_roles_can_qualify_early()
    {
        await using var w = await WorldAsync();
        var roles = new Dictionary<AgentTaskRole, DesktopLegacyWorld.Handle>();
        foreach (var role in Enum.GetValues<AgentTaskRole>())
            roles[role] = await w.AddTaskAsync(t => t.Role = role, shape: "none", ageHours: 13);
        var tick = await w.TickAsync();
        var rows = await w.RowsAsync(tick.RunId);
        foreach (var (role, task) in roles)
        {
            var early = role is AgentTaskRole.Plan or AgentTaskRole.Review or AgentTaskRole.Investigate or AgentTaskRole.TestDesign;
            rows.Single(r => r.TaskId == task.Id).ReasonCode.ShouldBe(early ? "directory_absent" : "settling", role.ToString());
        }
        tick.Eligible.ShouldBe(4);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Plan_awaiting_land_or_published_only_to_its_own_branch_keeps_its_checkout(bool nextLand)
    {
        await using var w = await WorldAsync();
        var task = await w.AddTaskAsync(t => t.NextStage = nextLand ? PipelineHandoffKind.Land : PipelineHandoffKind.Review,
            nextLand ? "base-only" : "pushed", ageHours: 13);
        var tick = await w.TickAsync();
        (await w.RowAsync(tick.RunId, task)).ReasonCode.ShouldBe("land_pending");
        (await w.ReleasesAsync(task)).ShouldBeEmpty();
        Directory.Exists(task.Path).ShouldBeTrue();
    }

    [Test]
    [Arguments(AgentTaskRole.Review)]
    [Arguments(AgentTaskRole.Plan)]
    public async Task Early_landing_holds_end_at_the_legacy_threshold_after_activation(AgentTaskRole role)
    {
        await using var w = await WorldAsync();
        var task = await w.AddTaskAsync(t =>
        {
            t.Role = role;
            if (role == AgentTaskRole.Plan) t.NextStage = PipelineHandoffKind.Land;
        }, shape: role == AgentTaskRole.Plan ? "base-only" : "pushed", ageHours: 47.5);
        if (role == AgentTaskRole.Review)
        {
            // The patch landed, but the original commit is only on the task branch.
            await w.Fixture.RequiredAsync(w.Fixture.Repository, "cherry-pick", "-x", task.FullRef);
            await w.Fixture.RequiredAsync(w.Fixture.Repository, "push", "origin", w.Fixture.TargetRef);
        }
        var origin = await w.OriginRefsAsync();
        (await w.RowAsync((await w.TickAsync()).RunId, task)).ReasonCode.ShouldBe("land_pending");
        w.Clock.Advance(TimeSpan.FromMinutes(30));
        var tick = await w.TickAsync();
        (tick.Filed, tick.Retired).ShouldBe((1, 1));
        await w.AssertRetiredAsync(task, origin);
    }

    [Test]
    [Arguments("remote_unverified")]
    [Arguments("source_dirty")]
    public async Task Early_backoff_until_hour_67_does_not_delay_the_shipped_48_hour_release(string reason, CancellationToken ct)
    {
        await using var w = await WorldAsync(activate: false);
        var task = await w.AddTaskAsync(ageHours: 12);
        var untracked = Path.Combine(task.Path, "untracked.txt");
        if (reason == "source_dirty") await File.WriteAllTextAsync(untracked, "keep", ct);
        var completed = w.Now.AddHours(-12);
        foreach (var age in new[] { 12, 13, 15, 19, 27, 43 })
        {
            w.Clock.Advance(completed.AddHours(age) - w.Now);
            if (age == 43 && reason == "remote_unverified") await w.Fixture.PushIndependentAsync("unfetched");
            await w.TickAsync();
        }
        var check = (await w.CheckCursorAsync(task)).ShouldNotBeNull();
        check.LastOutcomeKey.ShouldEndWith("|" + reason);
        (check.NotBefore - check.LastEvaluatedAt).ShouldBe(TimeSpan.FromHours(24));
        w.Clock.Advance(TimeSpan.FromHours(1));
        if (reason == "source_dirty") File.Delete(untracked);
        var origin = await w.OriginRefsAsync();
        w.Clock.Advance(TimeSpan.FromHours(4));
        var tick = await w.TickAsync();
        (tick.Filed, tick.Retired).ShouldBe((1, 1));
        await w.AssertRetiredAsync(task, origin);
    }

    [Test]
    public async Task Five_early_exceptions_leave_the_legacy_retry_budget_intact(CancellationToken ct)
    {
        await using var w = await WorldAsync(activate: false);
        var task = await w.AddTaskAsync(ageHours: 12);
        var origin = await w.OriginRefsAsync();
        var completed = w.Now.AddHours(-12);
        foreach (var age in new[] { 12, 13, 15, 19, 27, 48 })
        {
            w.Clock.Advance(completed.AddHours(age) - w.Now);
            await using var scope = w.Host.Services.CreateAsyncScope();
            var policy = scope.ServiceProvider.GetRequiredService<DesktopLegacyReleasePolicyService>();
            policy.DesktopBoundaryAsync = (stage, _, _) => stage == "before:legacy-precheck"
                ? throw new InvalidOperationException("injected pre-check failure") : Task.CompletedTask;
            var tick = await policy.RunTickAsync(ct);
            (await w.RowAsync(tick.RunId, task)).ReasonCode.ShouldBe("release_failed", $"hour {age}");
            var retry = (await w.RetryCursorAsync(task)).ShouldNotBeNull();
            if (age == 27) retry.LastOutcomeKey.ShouldBe("retry|5|release_failed");
            if (age == 48) retry.LastOutcomeKey.ShouldBe("retry|1|release_failed");
        }
        w.Clock.Advance(TimeSpan.FromHours(1));
        (await w.TickAsync()).Retired.ShouldBe(1);
        await w.AssertRetiredAsync(task, origin);
    }

    [Test]
    public async Task Missing_report_still_uses_the_legacy_release_at_48_hours_after_activation()
    {
        await using var w = await WorldAsync();
        var task = await w.AddTaskAsync(t =>
        {
            t.Role = AgentTaskRole.Investigate;
            t.Status = AgentTaskStatus.Canceled;
            t.Result = " ";
        }, ageHours: 47);
        var origin = await w.OriginRefsAsync();
        (await w.RowAsync((await w.TickAsync()).RunId, task)).ReasonCode.ShouldBe("report_missing");
        w.Clock.Advance(TimeSpan.FromHours(1));
        var tick = await w.TickAsync();
        (tick.Filed, tick.Retired).ShouldBe((1, 1));
        await w.AssertRetiredAsync(task, origin);
        var release = (await w.ReleasesAsync(task)).Single();
        release.ReportDigest.ShouldBeNull();
        release.MissingReportReviewed.ShouldBeFalse();
    }

    [Test]
    public async Task Review_waits_for_retention_then_preview_and_dry_tick_leave_both_refs_and_checkout_intact()
    {
        await using var w = await WorldAsync();
        w.Clock.Advance(TimeSpan.FromTicks(TimeSpan.TicksPerSecond - w.Now.Ticks % TimeSpan.TicksPerSecond));
        var a = await w.AddTaskAsync(t => t.Role = AgentTaskRole.Review, "base-only", ageHours: 12);
        var origin = await w.OriginRefsAsync();
        var before = await w.SnapshotAsync(a.Path);
        w.Retention.Value.MinTerminalHours = 13;
        w.Clock.Advance(TimeSpan.FromHours(1) - TimeSpan.FromTicks(10));
        (await w.RowAsync((await w.TickAsync()).RunId, a)).ReasonCode.ShouldBe("settling");
        w.Clock.Advance(TimeSpan.FromTicks(10));
        var preview = await w.TickAsync(preview: true);
        (await w.RowAsync(preview.RunId, a)).ReasonCode.ShouldBe("would_release");
        w.Settings.Value.Execute = false;
        (await w.RowAsync((await w.TickAsync()).RunId, a)).ReasonCode.ShouldBe("would_release");
        await w.AssertIntactAsync(a, before);

        w.Settings.Value.Execute = true;
        var tick = await w.TickAsync();
        (tick.Filed, tick.Retired).ShouldBe((1, 1));
        await AssertRemovedAsync(w, a, tick, origin);
    }

    [Test]
    public async Task Only_the_reported_finished_unleased_owner_without_a_live_session_or_continuation_goes()
    {
        await using var w = await WorldAsync();
        var session = Guid.NewGuid();
        await using var db = w.Db();
        db.AgentSessions.Add(new AgentSession
        {
            Id = session, DefinitionName = "claude", AgentKind = AgentKind.ClaudeCode, Status = SessionStatus.Running,
            Cwd = Path.Combine(w.Fixture.Root, "elsewhere"), Cols = 80, Rows = 24, CreatedAt = w.Now, StartedAt = w.Now, LastSeenAt = w.Now,
        });
        await db.SaveChangesAsync();
        var followed = await w.AddTaskAsync(t => t.Role = AgentTaskRole.Investigate, "base-only", ageHours: 13);
        var followUp = await w.AddTaskAsync(t =>
        {
            t.FollowUpOfTaskId = followed.Id;
            t.Workspace = WorkspaceMode.Shared;
            t.Status = AgentTaskStatus.Queued;
            t.CompletedAt = null;
        }, shape: "none");
        var holds = new (DesktopLegacyWorld.Handle Task, string Reason)[]
        {
            (followed, "dependent_open"),
            (await w.AddTaskAsync(t => t.Status = AgentTaskStatus.Working, ageHours: 13), "live_owner"),
            (await w.AddTaskAsync(t => t.Result = " ", ageHours: 13), "report_missing"),
            (await w.AddTaskAsync(t => t.AgentSessionId = session, ageHours: 13), "live_session"),
            (await w.AddTaskAsync(t => t.RemoteWorkspaceSlotId = "ws-03", ageHours: 13), "slot_leased"),
            (await w.AddTaskAsync(ageHours: 11.99), "settling"),
            (await w.AddTaskAsync(t => t.Role = AgentTaskRole.Code, ageHours: 13), "settling"),
        };
        var review = await w.AddTaskAsync(t => t.Role = AgentTaskRole.Review, "base-only", ageHours: 12);
        var origin = await w.OriginRefsAsync();
        w.ClearTrace();
        var tick = await w.TickAsync();
        var rows = await w.RowsAsync(tick.RunId);
        foreach (var (task, reason) in holds)
        {
            rows.Single(r => r.TaskId == task.Id).ReasonCode.ShouldBe(reason);
            Directory.Exists(task.Path).ShouldBeTrue(reason);
            (await w.ReleasesAsync(task)).ShouldBeEmpty(reason);
            w.AssertNoGit(task);
        }
        await AssertRemovedAsync(w, review, tick, origin);
        await db.AgentTasks.Where(t => t.Id == followUp.Id).ExecuteUpdateAsync(u =>
            u.SetProperty(t => t.Status, AgentTaskStatus.Succeeded).SetProperty(t => t.CompletedAt, w.Now));
        await AssertRemovedAsync(w, followed, await w.TickAsync(), origin);
    }

    [Test]
    public async Task Repeated_dirty_and_unpublished_checks_log_the_reason_once_per_folder()
    {
        await using var w = await WorldAsync();
        var dirty = await w.AddTaskAsync(ageHours: 13);
        var local = await w.AddTaskAsync(shape: "pushed-then-commit", ageHours: 13);
        await File.WriteAllTextAsync(Path.Combine(dirty.Path, "new.txt"), "keep");
        var first = await w.TickAsync();
        w.Clock.Advance(TimeSpan.FromHours(2));
        w.ClearTrace();
        var second = await w.TickAsync();
        var log = (RecordingLogger<DesktopLegacyReleasePolicyService>)w.Host.Services
            .GetRequiredService<ILogger<DesktopLegacyReleasePolicyService>>();
        foreach (var (task, reason) in new[] { (dirty, "source_dirty"), (local, "unpushed") })
        {
            (await w.RowAsync(first.RunId, task)).ReasonCode.ShouldBe(reason);
            w.Prechecked(task).ShouldBeTrue();
            (await w.RowsAsync(second.RunId)).ShouldNotContain(r => r.TaskId == task.Id);
            log.Entries.Count(e => Equals(e.State.GetValueOrDefault("Path"), task.Path)
                && Equals(e.State.GetValueOrDefault("Reason"), reason)).ShouldBe(1);
            Directory.Exists(task.Path).ShouldBeTrue();
            (await w.ReleasesAsync(task)).ShouldBeEmpty();
        }
    }

    [Test]
    public async Task Continuation_queued_after_filing_blocks_the_guarded_removal()
    {
        await using var w = await WorldAsync();
        var task = await w.AddTaskAsync(shape: "base-only", ageHours: 13);
        var continuation = await w.AddTaskAsync(t =>
        {
            t.FollowUpOfTaskId = task.Id;
            t.Workspace = WorkspaceMode.Shared;
        }, shape: "none");
        w.Host.RetirementCut.Cut = "release-after";
        w.Host.RetirementCut.Pause = async () =>
        {
            // One transition at the commit boundary, without re-entering the SaveChanges interceptor.
            w.Host.RetirementCut.Pause = null;
            await using var db = w.Db();
            await db.AgentTasks.Where(t => t.Id == continuation.Id).ExecuteUpdateAsync(u =>
                u.SetProperty(t => t.Status, AgentTaskStatus.Queued).SetProperty(t => t.CompletedAt, (DateTime?)null));
        };
        var tick = await w.TickAsync();
        tick.Filed.ShouldBe(1);
        Directory.Exists(task.Path).ShouldBeTrue();
        (await w.RegisteredAsync(task.Path)).ShouldBeTrue();
        (await w.BranchExistsAsync(task)).ShouldBeTrue();
        (await w.RowAsync(tick.RunId, task)).ReasonCode.ShouldBe("dependent_open");
    }

    [Test]
    public async Task Interrupted_completion_replays_the_journal_without_removing_the_branch()
    {
        await using var w = await WorldAsync();
        var task = await w.AddTaskAsync(t => t.Role = AgentTaskRole.TestDesign, ageHours: 13);
        await w.Fixture.RequiredAsync(w.Fixture.Repository, "merge", "--ff-only", task.FullRef);
        await w.Fixture.RequiredAsync(w.Fixture.Repository, "commit", "--allow-empty", "-m", "advance target");
        await w.Fixture.RequiredAsync(w.Fixture.Repository, "push", "origin", "refs/heads/master");
        var origin = await w.OriginRefsAsync();
        using var stop = new CancellationTokenSource();
        w.Host.RetirementCut.Cut = "terminal-before";
        w.Host.RetirementCut.Pause = () =>
        {
            stop.Cancel();
            return Task.FromCanceled(stop.Token);
        };
        await using (var scope = w.Host.Services.CreateAsyncScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<DesktopLegacyReleasePolicyService>();
            await Should.ThrowAsync<OperationCanceledException>(() => service.RunTickAsync(stop.Token));
        }
        w.Host.RetirementCut.Cut = null;
        Directory.Exists(task.Path).ShouldBeFalse();
        (await w.AttemptsAsync(task)).Single().BranchRemoved.ShouldBe(false);
        w.Clock.Advance(TimeSpan.FromDays(2));
        var tick = await w.TickAsync();
        (tick.Filed, tick.Retired).ShouldBe((0, 1));
        await AssertRemovedAsync(w, task, tick, origin);
        (await w.AttemptsAsync(task)).Count.ShouldBe(1);
    }

    [Test]
    public async Task Ten_inspections_exhaust_the_batch_even_when_all_are_held()
    {
        await using var w = await WorldAsync();
        for (var i = 0; i < 11; i++)
        {
            var task = await w.AddTaskAsync(shape: "none", ageHours: 13);
            Directory.CreateDirectory(task.Path);
        }
        var rows = await w.RowsAsync((await w.TickAsync()).RunId);
        rows.Count(r => r.ReasonCode == "main_worktree").ShouldBe(10);
        rows.Count(r => r.ReasonCode == "over_cap").ShouldBe(1);
    }

    private static async Task AssertRemovedAsync(DesktopLegacyWorld w, DesktopLegacyWorld.Handle task,
        DesktopLegacyReleasePolicyService.TickResult tick, string origin)
    {
        var release = (await w.ReleasesAsync(task)).Single();
        release.State.ShouldBe(WorktreeRetirementState.Complete);
        release.DestinationFullRef.ShouldBe("refs/heads/master");
        release.ReportDigest.ShouldNotBeNull();
        release.BranchRemovedAt.ShouldBeNull();
        (await w.RowAsync(tick.RunId, task)).BranchRemoved.ShouldBe(false);
        Directory.Exists(task.Path).ShouldBeFalse();
        (await w.RegisteredAsync(task.Path)).ShouldBeFalse();
        (await w.ReadAsync(w.Fixture.Repository, "rev-parse", task.FullRef)).Trim().ShouldBe(release.SourceSha);
        (await w.OriginRefsAsync()).ShouldBe(origin);
    }
}
