using System.Diagnostics;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Agents;
using Antiphon.Server.Infrastructure.Git;
using Hangfire;
using Hangfire.InMemory;
using Hangfire.Storage;
using Microsoft.Extensions.DependencyInjection;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2711: the nightly git maintenance. The decisions run against a recording process and a fake
/// store over plain directories (no git child). One case runs real git on its own small repository,
/// and one reads the Running land requests from an isolated schema.
/// </summary>
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class RepositoryGitMaintenanceTests
{
    /// <summary>The config is written first, then the four steps run in order, each with the pack thread
    /// and time limits. A duplicate path, a worktree (.git file), a subfolder and a missing path are not maintained.</summary>
    [Test]
    [Timeout(30_000)]
    public async Task C2711_pass_writes_config_then_runs_four_steps_in_order_on_main_repositories_only()
    {
        using var root = new TempRoot();
        var repo = root.Repository("main");
        var worktree = Directory.CreateDirectory(Path.Combine(root.Path, "worktree")).FullName;
        await File.WriteAllTextAsync(Path.Combine(worktree, ".git"), "gitdir: elsewhere");
        var subfolder = Directory.CreateDirectory(Path.Combine(repo, "agents", "x")).FullName;
        var store = new FakeStore([repo, repo + Path.DirectorySeparatorChar, worktree, subfolder, Path.Combine(root.Path, "missing")]);
        var process = new RecordingProcess();

        var rows = await Service(store, process, new RepositoryGitMaintenanceSettings { PackThreads = 3, StepTimeoutMinutes = 7 })
            .RunAsync(CancellationToken.None);

        rows.ShouldHaveSingleItem().Outcome.ShouldBe("ran");
        rows[0].Repository.ShouldBe(repo);
        process.Calls.Select(c => c.Repository).Distinct().ShouldBe([repo]);
        process.Calls.Select(c => string.Join(' ', c.Arguments)).ShouldBe([
            "config --local maintenance.auto false",
            "config --local gc.auto 0",
            "-c pack.threads=3 maintenance run --task=pack-refs",
            "-c pack.threads=3 maintenance run --task=commit-graph",
            "-c pack.threads=3 maintenance run --task=loose-objects",
            "-c pack.threads=3 maintenance run --task=incremental-repack",
        ]);
        process.Calls.Skip(2).ShouldAllBe(c => c.Limit == TimeSpan.FromMinutes(7));
        store.LandReads.ShouldBe(4, "the gate is read before each of the four steps");
    }

    /// <summary>A Running land in its git, push or confirm phase defers the pass before any step; queue,
    /// admission and build do not.</summary>
    [Test]
    [Timeout(30_000)]
    [Arguments("git", true)]
    [Arguments("push", true)]
    [Arguments("confirm", true)]
    [Arguments("build", false)]
    [Arguments("admission", false)]
    public async Task C2711_land_phase_gate_defers_before_any_step(string phase, bool defers)
    {
        using var root = new TempRoot();
        var repo = root.Repository("main");
        var store = new FakeStore([repo]) { Lands = _ => [RunningLand(phase)] };
        var process = new RecordingProcess();

        var row = (await Service(store, process).RunAsync(CancellationToken.None)).ShouldHaveSingleItem();

        if (defers)
        {
            row.Outcome.ShouldBe("deferred");
            row.Reason.ShouldNotBeNull().ShouldStartWith("landing_" + phase + " task=");
            row.Reason.ShouldEndWith(" before=pack-refs");
            process.Calls.ShouldBeEmpty();
        }
        else
        {
            row.Outcome.ShouldBe("ran");
            process.Calls.Count.ShouldBe(6);
        }
    }

    /// <summary>A land that reaches its git phase while a step runs stops the pass before the next step.</summary>
    [Test]
    [Timeout(30_000)]
    public async Task C2711_land_starting_mid_pass_stops_before_the_next_step()
    {
        using var root = new TempRoot();
        var repo = root.Repository("main");
        var store = new FakeStore([repo]) { Lands = read => read >= 2 ? [RunningLand("push")] : [] };
        var process = new RecordingProcess();

        var row = (await Service(store, process).RunAsync(CancellationToken.None)).ShouldHaveSingleItem();

        row.Outcome.ShouldBe("deferred");
        row.Reason.ShouldNotBeNull().ShouldEndWith(" before=loose-objects");
        process.Calls.Select(c => c.Arguments[^1]).ShouldBe(["false", "0", "--task=pack-refs", "--task=commit-graph"]);
    }

    /// <summary>The release lane's native-run lock (release cut, nightly, Impact) defers the pass.</summary>
    [Test]
    [Timeout(30_000)]
    public async Task C2711_release_lane_lock_defers_the_pass()
    {
        using var root = new TempRoot();
        var repo = root.Repository("main");
        var laneLock = Path.Combine(root.Path, "native-run.lock");
        await File.WriteAllTextAsync(laneLock, "{}");
        var process = new RecordingProcess();

        var row = (await Service(new FakeStore([repo]), process, new RepositoryGitMaintenanceSettings { ReleaseLaneLockPath = laneLock })
            .RunAsync(CancellationToken.None)).ShouldHaveSingleItem();

        row.Outcome.ShouldBe("deferred");
        row.Reason.ShouldBe("release_lane_active before=pack-refs");
        process.Calls.ShouldBeEmpty();
        File.Exists(laneLock).ShouldBeTrue();
    }

    /// <summary>An existing maintenance.lock stops the repository before any write. One older than a day raises
    /// one attention item that says what to do; a younger one raises nothing. The pass never deletes it.</summary>
    [Test]
    [Timeout(30_000)]
    [Arguments(48, true)]
    [Arguments(1, false)]
    public async Task C2711_maintenance_lock_skips_and_only_a_day_old_lock_raises_attention(int ageHours, bool raises)
    {
        using var root = new TempRoot();
        var repo = root.Repository("main");
        var lockPath = Path.Combine(repo, ".git", "objects", "maintenance.lock");
        await File.WriteAllTextAsync(lockPath, "");
        File.SetLastWriteTimeUtc(lockPath, DateTime.UtcNow.AddHours(-ageHours));
        var process = new RecordingProcess();
        var state = new RepositoryGitMaintenanceState(Options.Create(new RepositoryGitMaintenanceSettings()), TimeProvider.System);

        var row = (await Service(new FakeStore([repo]), process, state: state).RunAsync(CancellationToken.None)).ShouldHaveSingleItem();

        row.Outcome.ShouldBe("skipped");
        row.Reason.ShouldBe("maintenance_lock before=pack-refs");
        process.Calls.ShouldBeEmpty("not even the config is written");
        File.Exists(lockPath).ShouldBeTrue("a lock is never deleted automatically");
        var items = state.Attention();
        if (!raises)
        {
            items.ShouldBeEmpty();
            return;
        }
        var item = items.ShouldHaveSingleItem();
        item.Kind.ShouldBe(AttentionKind.RepositoryMaintenanceNeeded);
        item.Severity.ShouldBe(AlertSeverity.Warning);
        item.Headline.ShouldContain("maintenance.lock is 48 h old");
        item.Headline.ShouldContain("then delete " + lockPath + " by hand");
        item.ConditionKey.ShouldBe("repository-git-maintenance:" + repo);

        File.Delete(lockPath);
        state.Attention().ShouldBeEmpty("the lock is read live, so removing it clears the item");
    }

    /// <summary>Loose objects, packs and loose refs above their limits raise one item naming each; at the limits nothing.</summary>
    [Test]
    [Timeout(30_000)]
    [Arguments(2, true)]
    [Arguments(3, false)]
    public async Task C2711_counts_above_limits_raise_one_item(int limit, bool raises)
    {
        using var root = new TempRoot();
        var repo = root.Repository("main");
        var git = Path.Combine(repo, ".git");
        foreach (var name in new[] { "aa/1", "aa/2", "bb/3" })
            root.File(Path.Combine(git, "objects", name));
        root.File(Path.Combine(git, "objects", "info", "not-an-object"));
        foreach (var name in new[] { "p1.pack", "p2.pack", "p3.pack", "p3.idx" })
            root.File(Path.Combine(git, "objects", "pack", name));
        foreach (var name in new[] { "heads/a", "heads/feat/b", "tags/c", "heads/d.lock" })
            root.File(Path.Combine(git, "refs", name));
        var state = new RepositoryGitMaintenanceState(Options.Create(new RepositoryGitMaintenanceSettings
            { LooseObjectLimit = limit, PackLimit = limit, LooseRefLimit = limit }), TimeProvider.System);

        var row = (await Service(new FakeStore([repo]), new RecordingProcess(), state: state).RunAsync(CancellationToken.None))
            .ShouldHaveSingleItem();

        (row.LooseObjects, row.Packs, row.LooseRefs).ShouldBe((3, 3, 3));
        var items = state.Attention();
        if (!raises)
        {
            items.ShouldBeEmpty();
            return;
        }
        var headline = items.ShouldHaveSingleItem().Headline;
        headline.ShouldContain("3 loose objects (limit 2)");
        headline.ShouldContain("3 packs (limit 2)");
        headline.ShouldContain("3 loose refs (limit 2)");
        headline.ShouldContain("git maintenance run --task=");
    }

    /// <summary>A failed step is reported and the next step still runs; a timed-out step stops the repository.</summary>
    [Test]
    [Timeout(30_000)]
    public async Task C2711_failed_step_is_reported_and_a_timed_out_step_stops_the_repository()
    {
        using var root = new TempRoot();
        var repo = root.Repository("main");
        var process = new RecordingProcess
        {
            Result = args => args[^1] switch
            {
                "--task=commit-graph" => new GitMaintenanceProcessResult(128, false),
                "--task=loose-objects" => new GitMaintenanceProcessResult(-1, true),
                _ => new GitMaintenanceProcessResult(0, false),
            },
        };

        var row = (await Service(new FakeStore([repo]), process).RunAsync(CancellationToken.None)).ShouldHaveSingleItem();

        row.Outcome.ShouldBe("failed");
        row.Reason.ShouldBe("commit-graph:exit=128,loose-objects:timeout");
        process.Calls.Select(c => c.Arguments[^1]).ShouldBe(
            ["false", "0", "--task=pack-refs", "--task=commit-graph", "--task=loose-objects"], "incremental-repack does not start");
    }

    /// <summary>A step stopped by its limit or by cancellation (a server shutdown) stops the repository and records
    /// the locks it could have taken that were written since it started. The attention item names one only once it is
    /// a minute old, says the step may have left it, and asks for a check that no git process runs. A lock older than
    /// the step is not named, and no lock is deleted. Deleting the named lock clears the item.</summary>
    [Test]
    [Timeout(30_000)]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2711_stopped_step_stops_the_repository_and_names_a_lock_it_may_have_left_once_a_minute_old(bool cancelled)
    {
        using var root = new TempRoot();
        var repo = root.Repository("main");
        var leftLock = Path.Combine(repo, ".git", "packed-refs.lock");
        var oldRefLock = Path.Combine(repo, ".git", "refs", "heads", "feat", "x.lock");
        root.File(oldRefLock);
        File.SetLastWriteTimeUtc(oldRefLock, DateTime.UtcNow.AddHours(-1));
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var (state, process) = await StoppedPackRefsAsync(root, repo, cancelled, clock, leftLock);

        var row = state.Last.ShouldHaveSingleItem();
        row.Outcome.ShouldBe("failed");
        row.Reason.ShouldBe(cancelled ? "pack-refs:cancelled" : "pack-refs:timeout");
        row.LeftLocks.Select(l => l.Path).ShouldBe([leftLock]);
        process.Calls.Select(c => c.Arguments[^1]).ShouldBe(["false", "0", "--task=pack-refs"], "no later step starts");
        state.Attention().ShouldBeEmpty("a lock younger than a minute may be a live git's brief hold");

        clock.Advance(RepositoryGitMaintenanceState.LeftLockMinimumAge + TimeSpan.FromSeconds(30));
        File.Exists(leftLock).ShouldBeTrue("a lock is never deleted automatically");
        File.Exists(oldRefLock).ShouldBeTrue();
        var item = state.Attention().ShouldHaveSingleItem();
        item.Kind.ShouldBe(AttentionKind.RepositoryMaintenanceNeeded);
        item.Headline.ShouldContain("the stopped step (" + row.Reason + ") may have left " + leftLock);
        item.Headline.ShouldContain("Check that no git process is running in this repository");
        item.Headline.ShouldNotContain(oldRefLock);

        File.Delete(leftLock);
        state.Attention().ShouldBeEmpty("the left locks are read live");
    }

    /// <summary>A lock another worktree's git holds while the step is stopped (.git/worktrees/**, index.lock) is not
    /// one the step could have taken: it is not recorded and not named.</summary>
    [Test]
    [Timeout(30_000)]
    public async Task C2711_a_lock_another_worktree_holds_while_the_step_is_stopped_is_not_named()
    {
        using var root = new TempRoot();
        var repo = root.Repository("main");
        var packedRefsLock = Path.Combine(repo, ".git", "packed-refs.lock");
        var worktreeIndexLock = Path.Combine(repo, ".git", "worktrees", "card-task-x", "index.lock");
        var worktreeHeadLock = Path.Combine(repo, ".git", "worktrees", "card-task-x", "HEAD.lock");
        var indexLock = Path.Combine(repo, ".git", "index.lock");
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var (state, _) = await StoppedPackRefsAsync(root, repo, cancelled: false, clock,
            packedRefsLock, worktreeIndexLock, worktreeHeadLock, indexLock);
        clock.Advance(RepositoryGitMaintenanceState.LeftLockMinimumAge + TimeSpan.FromSeconds(30));

        state.Last.ShouldHaveSingleItem().LeftLocks.Select(l => l.Path).ShouldBe([packedRefsLock]);
        var item = state.Attention().ShouldHaveSingleItem();
        item.Headline.ShouldContain(packedRefsLock);
        item.Headline.ShouldNotContain(worktreeIndexLock);
        item.Headline.ShouldNotContain(worktreeHeadLock);
        item.Headline.ShouldNotContain(indexLock);
    }

    /// <summary>A left lock the operator deleted and a later git re-created (a land's branch delete takes
    /// packed-refs.lock) has a new write time: it is not the lock the step left and is not named.</summary>
    [Test]
    [Timeout(30_000)]
    public async Task C2711_a_recreated_left_lock_is_not_named()
    {
        using var root = new TempRoot();
        var repo = root.Repository("main");
        var packedRefsLock = Path.Combine(repo, ".git", "packed-refs.lock");
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var (state, _) = await StoppedPackRefsAsync(root, repo, cancelled: false, clock, packedRefsLock);
        clock.Advance(RepositoryGitMaintenanceState.LeftLockMinimumAge + TimeSpan.FromSeconds(30));
        var recorded = state.Last.ShouldHaveSingleItem().LeftLocks.ShouldHaveSingleItem();
        state.Attention().ShouldHaveSingleItem().Headline.ShouldContain(packedRefsLock);

        File.Delete(packedRefsLock);
        root.File(packedRefsLock);
        File.SetLastWriteTimeUtc(packedRefsLock, recorded.WrittenUtc.AddSeconds(5));

        state.Attention().ShouldBeEmpty("the same path with another write time is another git's lock");
    }

    /// <summary>Runs one pass whose pack-refs step writes <paramref name="writtenDuringStep"/> and is then stopped by its
    /// limit or by cancellation. The state reads time from <paramref name="clock"/>.</summary>
    private static async Task<(RepositoryGitMaintenanceState State, RecordingProcess Process)> StoppedPackRefsAsync(
        TempRoot root, string repo, bool cancelled, TimeProvider clock, params string[] writtenDuringStep)
    {
        using var cts = new CancellationTokenSource();
        var process = new RecordingProcess
        {
            Result = args =>
            {
                if (args[^1] != "--task=pack-refs")
                    return new GitMaintenanceProcessResult(0, false);
                foreach (var path in writtenDuringStep)
                    root.File(path);
                if (!cancelled)
                    return new GitMaintenanceProcessResult(-1, true);
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            },
        };
        var state = new RepositoryGitMaintenanceState(Options.Create(new RepositoryGitMaintenanceSettings()), clock);

        try { await Service(new FakeStore([repo]), process, state: state).RunAsync(cts.Token); }
        catch (OperationCanceledException) when (cancelled) { }
        return (state, process);
    }

    /// <summary>Only the repositories in RepositoryGitMaintenance:Repositories are maintained: another project's
    /// repository that is not listed gets no git call, so its config is never written.</summary>
    [Test]
    [Timeout(30_000)]
    public async Task C2711_an_unlisted_project_repository_is_untouched()
    {
        using var root = new TempRoot();
        var listed = root.Repository("antiphon");
        var unlisted = root.Repository("other-project");
        var process = new RecordingProcess();

        var rows = await Service(new FakeStore([listed, unlisted]), process,
            new RepositoryGitMaintenanceSettings { Repositories = listed }).RunAsync(CancellationToken.None);

        rows.ShouldHaveSingleItem().Repository.ShouldBe(listed);
        process.Calls.ShouldNotBeEmpty();
        process.Calls.Select(c => c.Repository).Distinct().ShouldBe([listed]);
    }

    /// <summary>Real git on a small generated repository: the config is written, refs are packed, a
    /// commit-graph is written and the loose objects go into a pack. Below-normal priority does not fail it.</summary>
    [Test]
    [Timeout(120_000)]
    public async Task C2711_real_git_pass_writes_config_packs_refs_and_objects()
    {
        using var root = new TempRoot();
        var repo = Directory.CreateDirectory(Path.Combine(root.Path, "real")).FullName;
        await Git(repo, "init", "-q", "-b", "master");
        await Git(repo, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "--allow-empty", "-m", "one");
        for (var i = 0; i < 5; i++)
            await Git(repo, "branch", "feat/card-" + i);
        var gitDir = Path.Combine(repo, ".git");
        var looseBefore = RepositoryGitMaintenanceService.CountLooseObjects(gitDir);
        looseBefore.ShouldBeGreaterThan(0);
        RepositoryGitMaintenanceService.CountLooseRefs(gitDir).ShouldBeGreaterThanOrEqualTo(6);

        var row = (await new RepositoryGitMaintenanceService(new FakeStore([repo]),
                new GitMaintenanceProcess(NullLogger<GitMaintenanceProcess>.Instance),
                new RepositoryGitMaintenanceState(Options.Create(new RepositoryGitMaintenanceSettings()), TimeProvider.System),
                Options.Create(new RepositoryGitMaintenanceSettings { ReleaseLaneLockPath = "", Repositories = repo }), TimeProvider.System,
                NullLogger<RepositoryGitMaintenanceService>.Instance)
            .RunAsync(CancellationToken.None)).ShouldHaveSingleItem();

        row.Outcome.ShouldBe("ran", row.Reason);
        (await Git(repo, "config", "--local", "maintenance.auto")).ShouldBe("false");
        (await Git(repo, "config", "--local", "gc.auto")).ShouldBe("0");
        row.LooseRefs.ShouldBe(0);
        row.Packs.ShouldBeGreaterThanOrEqualTo(1);
        (File.Exists(Path.Combine(gitDir, "objects", "info", "commit-graph"))
            || Directory.Exists(Path.Combine(gitDir, "objects", "info", "commit-graphs"))).ShouldBeTrue("commit-graph written");
    }

    /// <summary>The store returns Running requests only, each with its own operation.</summary>
    [Test]
    [Timeout(60_000)]
    public async Task C2711_store_lists_running_land_requests_with_their_operation()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var running = SeedTask(db);
        var done = SeedTask(db);
        var landing = new AgentTaskLanding
        {
            Id = Guid.NewGuid(), TaskId = running.Id, SchemaVersion = 3, Active = true, Phase = LandPhase.Prepared,
            Publication = LandPublicationOutcome.Unconfirmed, RepositoryPath = "/repo", WorktreePath = "/trees/x",
            CommonDirectory = "/repo/.git", GitDirectory = "/repo/.git", SourceFullRef = "refs/heads/feat/x",
            TargetFullRef = "refs/heads/master", DestinationFullRef = "refs/heads/master",
            OriginalSourceSha = new string('a', 40), TargetBeforeSha = new string('b', 40),
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        db.AgentTaskLandings.Add(landing);
        await db.SaveChangesAsync();
        db.AgentTaskLandRequests.Add(Request(running.Id, LandRequestState.Running, landing.Id));
        db.AgentTaskLandRequests.Add(Request(done.Id, LandRequestState.Completed, null));
        await db.SaveChangesAsync();

        var store = new RepositoryGitMaintenanceStore(db);
        var lands = await store.ListRunningLandsAsync(CancellationToken.None);

        var (request, operation) = lands.ShouldHaveSingleItem();
        request.TaskId.ShouldBe(running.Id);
        operation.ShouldNotBeNull().Id.ShouldBe(landing.Id);
        LandRequestStatusDto.CurrentPhase(request, operation).Phase.ShouldBe("git");
    }

    /// <summary>The switch: enabled registers the daily London job, disabled removes it.</summary>
    [Test]
    [Timeout(30_000)]
    public async Task C2711_switch_registers_the_daily_job_and_off_removes_it()
    {
        var storage = new InMemoryStorage(HangfireConfiguration.CreateStorageOptions(new HangfireSettings()));
        var manager = new RecurringJobManager(storage);

        HangfireConfiguration.RegisterRepositoryGitMaintenanceJob(manager, new RepositoryGitMaintenanceSettings());
        using (var before = storage.GetConnection())
        {
            var job = before.GetRecurringJobs().ShouldHaveSingleItem();
            job.Id.ShouldBe("antiphon:repository-git-maintenance");
            job.Cron.ShouldBe("0 23 * * *");
            job.TimeZoneId.ShouldBe("Europe/London");
        }

        HangfireConfiguration.RegisterRepositoryGitMaintenanceJob(manager, new RepositoryGitMaintenanceSettings { Enabled = false });
        using var after = storage.GetConnection();
        after.GetRecurringJobs().ShouldBeEmpty();
        await System.Threading.Tasks.Task.CompletedTask;
    }

    /// <summary>The Attention feed carries the state's item when the state is registered.</summary>
    [Test]
    [Timeout(60_000)]
    public async Task C2711_attention_feed_carries_the_maintenance_item()
    {
        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<ISessionRunnerClient>(new AttentionServiceFixture.FakeRunnerClient());
        services.AddLogging();
        services.AddScoped(_ => new AppDbContext(TestDbFixture.CreateDbContextOptions()));
        services.AddScoped<IAttentionStore, AttentionStore>();
        services.AddScoped<AttentionService>();
        services.AddSingleton(Options.Create(new RepositoryGitMaintenanceSettings { PackLimit = 1 }));
        services.AddSingleton<RepositoryGitMaintenanceState>();
        await using var provider = services.BuildServiceProvider();
        var repo = "/c2711/" + Guid.NewGuid().ToString("N");
        provider.GetRequiredService<RepositoryGitMaintenanceState>()
            .Record([new RepositoryGitMaintenanceObservation(repo, "ran", null, 0, 2, 0, DateTimeOffset.UtcNow, [])]);

        await using var scope = provider.CreateAsyncScope();
        var feed = await scope.ServiceProvider.GetRequiredService<AttentionService>()
            .GetAsync(CancellationToken.None, includeProgressProbe: false);

        feed.Items.Where(item => item.Kind == AttentionKind.RepositoryMaintenanceNeeded)
            .ShouldHaveSingleItem().ConditionKey.ShouldBe("repository-git-maintenance:" + repo);
    }

    private static RepositoryGitMaintenanceService Service(FakeStore store, RecordingProcess process,
        RepositoryGitMaintenanceSettings? settings = null, RepositoryGitMaintenanceState? state = null)
    {
        settings ??= new RepositoryGitMaintenanceSettings();
        if (settings.Repositories == new RepositoryGitMaintenanceSettings().Repositories)
            settings.Repositories = string.Join(';', store.Repositories);
        if (settings.ReleaseLaneLockPath.StartsWith(@"C:\Antiphon", StringComparison.Ordinal))
            settings.ReleaseLaneLockPath = "";
        var options = Options.Create(settings);
        return new RepositoryGitMaintenanceService(store, process, state ?? new RepositoryGitMaintenanceState(options, TimeProvider.System),
            options, TimeProvider.System, NullLogger<RepositoryGitMaintenanceService>.Instance);
    }

    private static (AgentTaskLandRequest, AgentTaskLanding?) RunningLand(string phase)
    {
        var request = Request(Guid.NewGuid(), LandRequestState.Running, null);
        request.StartedAt = DateTime.UtcNow;
        AgentTaskLanding? landing = phase switch
        {
            "git" => new AgentTaskLanding { Phase = LandPhase.Prepared, CreatedAt = DateTime.UtcNow },
            "push" => new AgentTaskLanding { Phase = LandPhase.PushStarted, PushStartedAt = DateTime.UtcNow },
            "confirm" => new AgentTaskLanding { Phase = LandPhase.PublicationConfirmed, RemoteConfirmedAt = DateTime.UtcNow },
            "build" => new AgentTaskLanding { Phase = LandPhase.Prepared, VerificationStartedAt = DateTime.UtcNow },
            _ => null,
        };
        LandRequestStatusDto.CurrentPhase(request, landing).Phase.ShouldBe(phase, "fixture phase");
        return (request, landing);
    }

    private static AgentTaskLandRequest Request(Guid taskId, LandRequestState state, Guid? landing) => new()
    {
        Id = Guid.NewGuid(), TaskId = taskId, RequestedAt = DateTime.UtcNow, State = state,
        IsPending = state is LandRequestState.Queued or LandRequestState.Running, LandingOperationId = landing,
        LastEvaluatedAt = DateTime.UtcNow, LastProgressAt = DateTime.UtcNow,
    };

    private static AgentTask SeedTask(AppDbContext db)
    {
        var id = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = id, RootTaskId = id, Title = "C2711", Goal = "C2711",
            Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Code, Workspace = WorkspaceMode.Worktree,
            WorkingDirectory = "/repo", RepoPath = "/repo", Status = AgentTaskStatus.Working,
            ReplyTo = AgentTaskReplyTo.None, CreatedAt = DateTime.UtcNow,
        };
        db.AgentTasks.Add(task);
        return task;
    }

    private static async Task<string> Git(string repo, params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = repo, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = await process.StandardOutput.ReadToEndAsync();
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        process.ExitCode.ShouldBe(0, string.Join(' ', args) + ": " + error);
        return output.Trim();
    }

    private sealed class FakeStore(IReadOnlyList<string> repositories) : IRepositoryGitMaintenanceStore
    {
        public Func<int, IReadOnlyList<(AgentTaskLandRequest, AgentTaskLanding?)>> Lands { get; init; } = _ => [];
        public int LandReads { get; private set; }
        public IReadOnlyList<string> Repositories => repositories;

        public Task<IReadOnlyList<(AgentTaskLandRequest Request, AgentTaskLanding? Landing)>> ListRunningLandsAsync(CancellationToken ct)
        {
            var read = LandReads++;
            return System.Threading.Tasks.Task.FromResult<IReadOnlyList<(AgentTaskLandRequest Request, AgentTaskLanding? Landing)>>(
                Lands(read).Select(x => (x.Item1, x.Item2)).ToList());
        }
    }

    private sealed class RecordingProcess : IGitMaintenanceProcess
    {
        public List<(string Repository, string[] Arguments, TimeSpan Limit)> Calls { get; } = [];
        public Func<string[], GitMaintenanceProcessResult> Result { get; init; } = _ => new GitMaintenanceProcessResult(0, false);

        public Task<GitMaintenanceProcessResult> RunAsync(string repository, IReadOnlyList<string> arguments, TimeSpan limit, CancellationToken ct)
        {
            var args = arguments.ToArray();
            Calls.Add((repository, args, limit));
            return System.Threading.Tasks.Task.FromResult(Result(args));
        }
    }

    private sealed class TempRoot : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("c2711-").FullName;

        public string Repository(string name)
        {
            var repo = System.IO.Path.Combine(Path, name);
            Directory.CreateDirectory(System.IO.Path.Combine(repo, ".git", "objects", "pack"));
            Directory.CreateDirectory(System.IO.Path.Combine(repo, ".git", "refs", "heads"));
            return System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(repo));
        }

        public void File(string path)
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            System.IO.File.WriteAllText(path, "");
        }

        public void Dispose() => ReadOnlyDirectory.Delete(Path);
    }
}
