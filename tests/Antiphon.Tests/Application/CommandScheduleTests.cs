using Antiphon.RepoCommands;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Orchestration;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// GitHub #257: the Command schedule kind, in process on an in-memory store, a fake commands catalog (the repo's commands.yaml at its
/// default branch head) and fake hosts (the server and runners). The API names a declared command and never carries its text; only
/// an admin makes, changes or fires one; a fire records the head SHA, refuses before anything runs when the command is undeclared or no
/// machine may run it, and a changed or failed run is a Needs me item until someone marks it seen. Nothing real runs.
/// </summary>
[Category("Unit")]
public sealed class CommandScheduleTests
{
    private const string Repo = "acme/tools";
    private const string HeadSha = "1111111111222222222233333333334444444444";

    private const string Commands = """
        commands:
          herdr-upstream-check:
            run: [scripts/antiphon.cmd, herdr-upstream-check]
            os: windows
            needs: [herdr]
            timeout: 45m
          nightly-clean:
            run: [scripts/clean.sh]
            os: linux
        """;

    private static readonly SchedulePrincipal Owner = new(ScheduleCreatorKind.Person, "maintainer", IsAdmin: true);

    private static CreateScheduleRequest CommandSchedule(string command = "herdr-upstream-check", string runner = "win-1", bool allowOverlap = false) => new(
        Name: "",
        Kind: ScheduleKind.Command,
        Repeat: ScheduleRepeat.Daily,
        AtLocal: "06:00",
        TimeZoneId: "UTC",
        Command: new ScheduledCommandRequest(Repo, command, runner, AllowOverlap: allowOverlap));

    [Test]
    public async Task A_command_schedule_names_a_declared_command_and_no_request_carries_command_text()
    {
        var world = new World();
        var created = await world.Schedules.CreateAsync(CommandSchedule(), CancellationToken.None, Owner);
        created.Command.ShouldBe(new ScheduledCommandRequest(Repo, "herdr-upstream-check", "win-1"));
        created.SkipIfPreviousOpen.ShouldBeTrue("a command skips a fire while the previous one runs, by default");
        created.Name.ShouldBe("daily: herdr-upstream-check (acme/tools)");

        (await RefusedAsync(() => world.Schedules.CreateAsync(CommandSchedule("deploy-prod"), CancellationToken.None, Owner))).ShouldContain("not declared");
        (await RefusedAsync(() => world.Schedules.CreateAsync(CommandSchedule("rm -rf /"), CancellationToken.None, Owner))).ShouldContain("never takes command text");

        // The API's command fields are names only: a repo, a declared command's name, a runner, the host and overlap.
        typeof(ScheduledCommandRequest).GetProperties().Select(p => p.Name).Order()
            .ShouldBe(["AllowOverlap", "Command", "Host", "Repo", "Runner"]);
        foreach (var type in new[] { typeof(CreateScheduleRequest), typeof(PatchScheduleRequest), typeof(ScheduledCommandRequest) })
            type.GetProperties().Select(p => p.Name).Intersect(["Run", "Argv", "CommandText", "Script", "Shell"]).ShouldBeEmpty(type.Name);
    }

    [Test]
    public async Task Only_an_admin_person_or_key_may_make_change_or_fire_a_command_schedule()
    {
        var world = new World();
        var person = new SchedulePrincipal(ScheduleCreatorKind.Person, "dev", IsAdmin: false);
        var operatorTask = new SchedulePrincipal(ScheduleCreatorKind.Task, null, IsAdmin: true, TaskId: Guid.NewGuid());
        foreach (var caller in new[] { person, operatorTask })
        {
            (await Should.ThrowAsync<ForbiddenException>(() => world.Schedules.CreateAsync(CommandSchedule(), CancellationToken.None, caller)))
                .Message.ShouldContain("runs code");
        }

        world.Catalog.Reads.ShouldBe(0, "who may run code is checked before the repo is read");
        var created = await world.Schedules.CreateAsync(CommandSchedule(), CancellationToken.None, Owner);
        await Should.ThrowAsync<ForbiddenException>(() => world.Schedules.FireNowAsync(created.Id, CancellationToken.None, person));
        await Should.ThrowAsync<ForbiddenException>(() => world.Schedules.PatchAsync(created.Id,
            new PatchScheduleRequest(created.ConcurrencyToken, Enabled: false), CancellationToken.None, person));
        var key = new SchedulePrincipal(ScheduleCreatorKind.ByoaKey, "maintainer", IsAdmin: true, ByoaKeyId: Guid.NewGuid(), KeyName: "ci");
        (await world.Schedules.CreateAsync(CommandSchedule(), CancellationToken.None, key)).Kind.ShouldBe(ScheduleKind.Command);
    }

    [Test]
    public async Task An_unknown_runner_and_a_connected_runner_that_cannot_run_it_are_refused_when_the_schedule_is_made()
    {
        var world = new World();
        (await RefusedAsync(() => world.Schedules.CreateAsync(CommandSchedule(runner: "nobody"), CancellationToken.None, Owner))).ShouldContain("no runner is called 'nobody'");

        world.Hosts.Targets["win-1"] = world.Hosts.Targets["win-1"] with { OptedIn = false };
        (await RefusedAsync(() => world.Schedules.CreateAsync(CommandSchedule(), CancellationToken.None, Owner))).ShouldContain("has not opted in");

        world.Hosts.Targets["win-1"] = world.Hosts.Targets["win-1"] with { OptedIn = true, Os = RepoCommandPlatform.Linux };
        (await RefusedAsync(() => world.Schedules.CreateAsync(CommandSchedule(), CancellationToken.None, Owner))).ShouldContain("runs on windows; this machine is linux");

        world.Hosts.Targets["win-1"] = world.Hosts.Targets["win-1"] with { Os = RepoCommandPlatform.Windows, Repos = ["acme/other"] };
        (await RefusedAsync(() => world.Schedules.CreateAsync(CommandSchedule(), CancellationToken.None, Owner))).ShouldContain("does not run commands of acme/tools");

        // A runner that is not connected now is checked at fire time instead (its preview says so).
        world.Hosts.Targets["win-1"] = world.Hosts.Targets["win-1"] with { Connected = false, OptedIn = false };
        var created = await world.Schedules.CreateAsync(CommandSchedule(), CancellationToken.None, Owner);
        var preview = await world.Schedules.PreviewExistingAsync(created.Id, CancellationToken.None, Owner);
        preview.Warnings.ShouldContain(w => w.Contains("is not connected now"));
        preview.Effect.ShouldContain("will run 'herdr-upstream-check' (scripts/antiphon.cmd herdr-upstream-check; windows, needs herdr, timeout 45m00s) from .antiphon/commands.yaml at main 1111111111");
        preview.Spend.ShouldBe("none");
    }

    [Test]
    public async Task The_direct_desktop_runner_answers_to_desktop_as_well_as_local_and_its_refusal_names_the_transport_secret()
    {
        // GitHub #256: the directory lists the direct desktop runner as "local"; its catalogue row says "desktop". Either names it, and
        // the schedule keeps "local". Not opting in there also means a missing transport secret, so the refusal says so.
        var world = new World();
        world.Hosts.Targets["local"] = new RepoCommandTarget("local", RepoCommandPlatform.Windows, ["herdr"], false, true, []);
        var refusal = await RefusedAsync(() => world.Schedules.CreateAsync(CommandSchedule(runner: "desktop"), CancellationToken.None, Owner));
        refusal.ShouldContain("Runner 'local' has not opted in");
        refusal.ShouldContain("SessionRunner:WorkspaceSlotSecretPath");

        world.Hosts.Targets["local"] = world.Hosts.Targets["local"] with { Tags = ["herdr", "scheduledCommandsV1"], OptedIn = true, Repos = [Repo] };
        var created = await world.Schedules.CreateAsync(CommandSchedule(runner: "Desktop"), CancellationToken.None, Owner);
        created.Command.ShouldBe(new ScheduledCommandRequest(Repo, "herdr-upstream-check", "local"));
        (await world.FireAsync(created.Id)).Where.ShouldBe("local");
    }

    [Test]
    public async Task A_fire_records_the_head_sha_and_a_changed_report_is_a_needs_me_item_until_someone_has_seen_it()
    {
        var world = new World();
        var created = await world.Schedules.CreateAsync(CommandSchedule(), CancellationToken.None, Owner);

        var job = await world.FireAsync(created.Id);
        var fire = world.Store.Fire(created.Id, 1);
        (fire.Outcome, fire.CommandSha).ShouldBe((ScheduleFireOutcome.CommandRunning, HeadSha));
        (job.Sha, job.Where, job.Name).ShouldBe((HeadSha, "win-1", "herdr-upstream-check"));
        job.Limit.ShouldBe(TimeSpan.FromMinutes(45) + TimeSpan.FromMinutes(15));

        var run = new RepoCommandRun(Repo, HeadSha, job.Name, job.Where, 0, false, null, 4_000, "checking\nherdr v0.10.0 released",
            """{"status":"changed","summary":"herdr v0.10.0 released","links":["https://github.com/herdrdev/herdr/releases/tag/v0.10.0"]}""", null);
        run = run with { Report = RepoCommandReport.TryParse(run.LastLine) };
        await world.Schedules.CompleteCommandAsync(job, run, CancellationToken.None);

        fire.Outcome.ShouldBe(ScheduleFireOutcome.CommandChanged);
        RepoCommandRun.FromJson(fire.CommandRunJson)!.LogTail.ShouldBe("checking\nherdr v0.10.0 released");
        var dto = (await world.Schedules.GetAsync(created.Id, CancellationToken.None)).Fires.ShouldNotBeNull().Single();
        dto.CommandSha.ShouldBe(HeadSha);
        dto.CommandRun.ShouldNotBeNull().Verdict.ShouldBe("changed");
        dto.CommandRun.Links.ShouldBe(["https://github.com/herdrdev/herdr/releases/tag/v0.10.0"]);

        var item = (await world.Schedules.CommandNeedsMeAsync("maintainer", isOperator: false, CancellationToken.None)).ShouldHaveSingleItem();
        (item.Kind, item.Audience, item.Title).ShouldBe((NeedsMeKind.JobReport, "me", "daily: herdr-upstream-check (acme/tools): herdr v0.10.0 released"));
        item.PrimaryAction.Url.ShouldBe($"/api/schedules/{created.Id:D}/fires/1/seen");
        item.Actions.ShouldContain(a => a.Url == "https://github.com/herdrdev/herdr/releases/tag/v0.10.0");
        (await world.Schedules.CommandNeedsMeAsync("someone-else", isOperator: true, CancellationToken.None)).ShouldBeEmpty("it has a creator");

        await world.Schedules.MarkFireSeenAsync(created.Id, 1, CancellationToken.None, Owner);
        fire.SeenBy.ShouldBe("maintainer");
        (await world.Schedules.CommandNeedsMeAsync("maintainer", isOperator: false, CancellationToken.None)).ShouldBeEmpty();
    }

    [Test]
    public async Task A_non_zero_exit_or_a_timeout_is_a_failed_fire_and_an_ok_run_is_quiet()
    {
        var world = new World();
        var created = await world.Schedules.CreateAsync(CommandSchedule(allowOverlap: true), CancellationToken.None, Owner);

        var first = await world.FireAsync(created.Id);
        await world.Schedules.CompleteCommandAsync(first, new RepoCommandRun(Repo, HeadSha, first.Name, first.Where, 3, false, null, 10, "boom", "boom", null),
            CancellationToken.None);
        world.Store.Fire(created.Id, 1).Outcome.ShouldBe(ScheduleFireOutcome.CommandFailed);
        world.Store.Fire(created.Id, 1).Detail.ShouldBe("herdr-upstream-check at 1111111111 on win-1: exit 3 in 0s, failed");

        var second = await world.FireAsync(created.Id);
        await world.Schedules.CompleteCommandAsync(second, new RepoCommandRun(Repo, HeadSha, second.Name, second.Where, null, true, null, 60_000, "", null, null),
            CancellationToken.None);
        world.Store.Fire(created.Id, 2).Outcome.ShouldBe(ScheduleFireOutcome.CommandFailed);

        var third = await world.FireAsync(created.Id);
        await world.Schedules.CompleteCommandAsync(third, new RepoCommandRun(Repo, HeadSha, third.Name, third.Where, 0, false, null, 10, "fine",
            """{"status":"ok","summary":"no change"}""", RepoCommandReport.TryParse("""{"status":"ok","summary":"no change"}""")), CancellationToken.None);
        world.Store.Fire(created.Id, 3).Outcome.ShouldBe(ScheduleFireOutcome.CommandOk);

        var items = await world.Schedules.CommandNeedsMeAsync("maintainer", isOperator: false, CancellationToken.None);
        items.Select(i => i.Kind).ShouldBe([NeedsMeKind.JobFailed, NeedsMeKind.JobFailed]);
        items[0].Title.ShouldBe("daily: herdr-upstream-check (acme/tools) failed");
    }

    [Test]
    public async Task A_fire_is_refused_before_anything_runs_when_the_command_left_the_head_or_no_runner_may_run_it()
    {
        var world = new World();
        var created = await world.Schedules.CreateAsync(CommandSchedule(), CancellationToken.None, Owner);

        world.Catalog.Text = "commands:\n  other:\n    run: [x]\n";
        await world.FireAsync(created.Id, expectJob: false);
        var refused = world.Store.Fire(created.Id, 1);
        (refused.Outcome, refused.CommandSha).ShouldBe((ScheduleFireOutcome.Refused, HeadSha));
        refused.Detail!.ShouldContain("'herdr-upstream-check' is not declared");

        world.Catalog.Text = Commands;
        world.Hosts.Targets["win-1"] = world.Hosts.Targets["win-1"] with { Tags = ["grok"] };
        await world.FireAsync(created.Id, expectJob: false);
        world.Store.Fire(created.Id, 2).Detail!.ShouldContain("needs herdr, which this machine does not advertise. Nothing ran.");

        var any = await world.Schedules.CreateAsync(CommandSchedule(runner: "any"), CancellationToken.None, Owner);
        await world.FireAsync(any.Id, expectJob: false);
        world.Store.Fire(any.Id, 1).Detail!.ShouldContain("no connected runner may run it");

        world.Hosts.Targets["win-1"] = world.Hosts.Targets["win-1"] with { Tags = ["herdr"] };
        (await world.FireAsync(any.Id)).Where.ShouldBe("win-1", "any picks the first connected runner that may run it");
        world.Hosts.Started.ShouldBeEmpty("the fire only hands the run to the command worker");
    }

    [Test]
    public async Task A_fire_is_skipped_while_the_previous_command_still_runs_and_interrupted_runs_fail_at_start()
    {
        var world = new World();
        var created = await world.Schedules.CreateAsync(CommandSchedule(), CancellationToken.None, Owner);
        await world.FireAsync(created.Id);
        await world.FireAsync(created.Id, expectJob: false);
        world.Store.Fire(created.Id, 2).Outcome.ShouldBe(ScheduleFireOutcome.SkippedPreviousOpen);

        (await world.Schedules.FailInterruptedCommandsAsync(CancellationToken.None)).ShouldBe(1);
        world.Store.Fire(created.Id, 1).Outcome.ShouldBe(ScheduleFireOutcome.CommandFailed);
        world.Store.Fire(created.Id, 1).Detail!.ShouldContain("interrupted");
        (await world.FireAsync(created.Id)).FireNumber.ShouldBe(3);
    }

    [Test]
    public void A_runner_status_maps_to_a_run_and_its_report_is_read_by_the_server()
    {
        var running = RepoCommandHosts.FromStatus(new PhoneHomeRepoCommandStatus(Guid.NewGuid(), PhoneHomeRepoCommandStatus.Running), Repo, HeadSha, "x", "win-1");
        (running.Running, running.Run).ShouldBe((true, null));

        var done = RepoCommandHosts.FromStatus(new PhoneHomeRepoCommandStatus(Guid.NewGuid(), PhoneHomeRepoCommandStatus.Done, 0, LastLine: """{"status":"changed"}"""),
            Repo, HeadSha, "x", "win-1");
        done.Run.ShouldNotBeNull().Verdict.ShouldBe("changed");

        var lost = RepoCommandHosts.FromStatus(new PhoneHomeRepoCommandStatus(Guid.NewGuid(), PhoneHomeRepoCommandStatus.Unknown), Repo, HeadSha, "x", "win-1");
        lost.Run.ShouldNotBeNull().Error!.ShouldContain("no longer knows this run");
    }

    [Test]
    public async Task The_command_worker_polls_until_the_run_ends_and_stops_waiting_after_the_limit()
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-14T06:00:00Z"));
        var job = new ScheduleCommandJob(Guid.NewGuid(), 1, Guid.NewGuid(), Repo, HeadSha, "herdr-upstream-check", "win-1", time.GetUtcNow().UtcDateTime,
            TimeSpan.FromMinutes(2));
        var done = new RepoCommandRun(Repo, HeadSha, job.Name, "win-1", 0, false, null, 30_000, "ok", null, null);
        var hosts = new SequenceHosts(runningPolls: 3, done);
        var worker = new ScheduleCommandHostedService(new ScheduleCommandQueue(), hosts, null!, Options.Create(new ScheduleSettings()), time,
            NullLogger<ScheduleCommandHostedService>.Instance);

        (await AdvanceUntilDoneAsync(worker.FollowAsync(job, CancellationToken.None), time)).ShouldBe(done);
        (hosts.Starts, hosts.Polls).ShouldBe((1, 3));

        var stuck = new SequenceHosts(runningPolls: int.MaxValue, done);
        var stuckWorker = new ScheduleCommandHostedService(new ScheduleCommandQueue(), stuck, null!, Options.Create(new ScheduleSettings()), time,
            NullLogger<ScheduleCommandHostedService>.Instance);
        var gaveUp = await AdvanceUntilDoneAsync(stuckWorker.FollowAsync(job, CancellationToken.None), time);
        gaveUp.Error!.ShouldContain("No result within 2m00s");
        gaveUp.Verdict.ShouldBe(RepoCommandReport.Failed);

        var unknown = new ScheduleCommandHostedService(new ScheduleCommandQueue(), new FakeHosts(), null!, Options.Create(new ScheduleSettings()), time,
            NullLogger<ScheduleCommandHostedService>.Instance);
        (await unknown.FollowAsync(job with { Where = "gone" }, CancellationToken.None)).Error.ShouldBe("No runner is called 'gone'.");
    }

    /// <summary>The validation errors a refused create carries, as one text.</summary>
    private static async Task<string> RefusedAsync(Func<Task> create) =>
        string.Join(" ", (await Should.ThrowAsync<ValidationException>(create)).Errors.Values.SelectMany(e => e));

    private static async Task<RepoCommandRun> AdvanceUntilDoneAsync(Task<RepoCommandRun> follow, FakeTimeProvider time)
    {
        for (var i = 0; i < 1_000 && !follow.IsCompleted; i++)
        {
            await Task.Delay(1);
            time.Advance(TimeSpan.FromSeconds(15));
        }

        return await follow.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private sealed class SequenceHosts(int runningPolls, RepoCommandRun result) : IRepoCommandHosts
    {
        public int Starts { get; private set; }
        public int Polls { get; private set; }

        public IReadOnlyList<string> KnownRunnerIds => ["win-1"];

        public Task<RepoCommandTarget?> DescribeAsync(string where, CancellationToken ct) =>
            Task.FromResult<RepoCommandTarget?>(new RepoCommandTarget(where, RepoCommandPlatform.Windows, [], true, true, [Repo]));

        public Task<RepoCommandProgress> StartAsync(RepoCommandTarget target, Guid runId, string repo, string sha, string name, CancellationToken ct)
        {
            Starts++;
            return Task.FromResult(new RepoCommandProgress(true, null));
        }

        public Task<RepoCommandProgress> ProgressAsync(RepoCommandTarget target, Guid runId, string repo, string sha, string name, CancellationToken ct)
        {
            Polls++;
            return Task.FromResult(Polls >= runningPolls && runningPolls != int.MaxValue ? new RepoCommandProgress(false, result) : new RepoCommandProgress(true, null));
        }
    }

    private sealed class World
    {
        public CommandStore Store { get; } = new();
        public FakeCatalog Catalog { get; } = new();
        public FakeHosts Hosts { get; } = new();
        public ScheduleFireQueue Fires { get; } = new();
        public ScheduleCommandQueue Commands { get; } = new();
        public ScheduleService Schedules { get; }

        public World()
        {
            var unitOfWork = new InMemoryDatabase().OpenUnitOfWork();
            Schedules = new ScheduleService(
                Store, unitOfWork, Fires, null!, null!, null!, new MockEventBus(), new OrchestratorControlState(),
                TimeProvider.System, Options.Create(new ScheduleSettings()), Options.Create(new DigestSettings { TimeZone = "UTC" }),
                NullLogger<ScheduleService>.Instance, commandCatalog: Catalog, commandHosts: Hosts, commandQueue: Commands);
        }

        /// <summary>Fire now, run the fire arm, and return the job it handed to the command worker.</summary>
        public async Task<ScheduleCommandJob> FireAsync(Guid id, bool expectJob = true)
        {
            await Schedules.FireNowAsync(id, CancellationToken.None, Owner);
            Fires.TryDequeue(out var claim).ShouldBeTrue();
            await Schedules.FireAsync(claim, CancellationToken.None);
            var jobs = new List<ScheduleCommandJob>();
            await using var reader = Commands.ReadAllAsync(new CancellationTokenSource(TimeSpan.FromMilliseconds(50)).Token).GetAsyncEnumerator();
            try
            {
                while (await reader.MoveNextAsync())
                    jobs.Add(reader.Current);
            }
            catch (OperationCanceledException)
            {
                // Drained.
            }

            if (!expectJob)
            {
                jobs.ShouldBeEmpty();
                return null!;
            }

            return jobs.ShouldHaveSingleItem();
        }
    }

    private sealed class FakeCatalog : IRepoCommandCatalog
    {
        public string Text { get; set; } = CommandScheduleTests.Commands;
        public int Reads { get; private set; }

        public Task<RepoCommandsAtHead> AtHeadAsync(ReviewHost host, string repo, CancellationToken ct)
        {
            Reads++;
            return Task.FromResult(new RepoCommandsAtHead("main", HeadSha, RepoCommandsFile.Parse(Text), null));
        }
    }

    private sealed class FakeHosts : IRepoCommandHosts
    {
        public Dictionary<string, RepoCommandTarget> Targets { get; } = new()
        {
            ["win-1"] = new RepoCommandTarget("win-1", RepoCommandPlatform.Windows, ["herdr", "scheduledCommandsV1"], true, true, [Repo]),
        };

        public List<Guid> Started { get; } = [];

        public IReadOnlyList<string> KnownRunnerIds => Targets.Keys.ToList();

        public Task<RepoCommandTarget?> DescribeAsync(string where, CancellationToken ct) =>
            Task.FromResult(where == ScheduledCommandRequest.Server
                ? new RepoCommandTarget(where, RepoCommandPlatform.Linux, [], true, true, null)
                : Targets.GetValueOrDefault(where));

        public Task<RepoCommandProgress> StartAsync(RepoCommandTarget target, Guid runId, string repo, string sha, string name, CancellationToken ct)
        {
            Started.Add(runId);
            return Task.FromResult(new RepoCommandProgress(true, null));
        }

        public Task<RepoCommandProgress> ProgressAsync(RepoCommandTarget target, Guid runId, string repo, string sha, string name, CancellationToken ct) =>
            Task.FromResult(new RepoCommandProgress(true, null));
    }

    /// <summary>Schedules and fires held by reference: a change to a row is visible at once, as a tracked entity's is.</summary>
    private sealed class CommandStore : IScheduleStore
    {
        private readonly List<Schedule> _schedules = [];
        private readonly List<ScheduleFire> _fires = [];

        public ScheduleFire Fire(Guid id, int number) => _fires.Single(f => f.ScheduleId == id && f.FireNumber == number);

        public void Add(Schedule row) => _schedules.Add(row);

        public void Add(ScheduleFire row)
        {
            row.Schedule = _schedules.Single(s => s.Id == row.ScheduleId);
            _fires.Add(row);
        }

        public Task<Schedule?> FindDetachedAsync(Guid id, CancellationToken ct) => Task.FromResult(_schedules.FirstOrDefault(s => s.Id == id));

        public Task<Schedule?> FindTrackedAsync(Guid id, CancellationToken ct) => FindDetachedAsync(id, ct);

        public Task<Schedule?> FindWithTargetsAsync(Guid id, CancellationToken ct) => FindDetachedAsync(id, ct);

        public Task<int> ClaimAsync(Guid id, int seenCount, DateTime? seenNext, int fireNumber, DateTime? next, DateTime now, bool manual, CancellationToken ct)
        {
            var row = _schedules.Single(s => s.Id == id);
            if (row.FireCount != seenCount)
                return Task.FromResult(0);
            row.FireCount = fireNumber;
            row.LastFiredAt = now;
            if (!manual)
                row.NextFireAt = next;
            return Task.FromResult(1);
        }

        public Task<ScheduleFire?> FindFireAsync(Guid scheduleId, int fireNumber, CancellationToken ct) =>
            Task.FromResult(_fires.FirstOrDefault(f => f.ScheduleId == scheduleId && f.FireNumber == fireNumber));

        public Task<ScheduleFire?> FindPreviousFireAsync(Guid id, int fireNumber, CancellationToken ct) =>
            Task.FromResult(_fires.Where(f => f.ScheduleId == id && f.FireNumber < fireNumber).MaxBy(f => f.FireNumber));

        public Task<List<ScheduleFire>> ListRecentFiresAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(_fires.Where(f => f.ScheduleId == id).OrderByDescending(f => f.FireNumber).ToList());

        public Task<List<ScheduleCommandNotice>> ListCommandNoticesAsync(DateTime since, CancellationToken ct) =>
            Task.FromResult(_fires
                .Where(f => f.Outcome is ScheduleFireOutcome.CommandChanged or ScheduleFireOutcome.CommandFailed && f.SeenAt is null && f.CompletedAt >= since)
                .OrderByDescending(f => f.CompletedAt)
                .Select(f => new ScheduleCommandNotice(f.ScheduleId, f.Schedule.Name, f.Schedule.CreatorLogin, f.Schedule.CommandRequestJson, f.FireNumber,
                    f.Outcome, f.Detail, f.CommandRunJson, f.CompletedAt!.Value))
                .ToList());

        public Task<int> FailRunningCommandsAsync(DateTime now, string detail, CancellationToken ct)
        {
            var running = _fires.Where(f => f.Outcome == ScheduleFireOutcome.CommandRunning).ToList();
            foreach (var fire in running)
            {
                fire.Outcome = ScheduleFireOutcome.CommandFailed;
                fire.Detail = detail;
                fire.CompletedAt = now;
            }

            return Task.FromResult(running.Count);
        }

        public Task<List<Schedule>> ListDueAsync(DateTime now, CancellationToken ct) => throw new NotSupportedException();
        public Task<Agent?> FindAgentAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<AgentSession?> FindSessionAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionQueuedMessage?> FindMessageAsync(Guid qid, CancellationToken ct) => throw new NotSupportedException();
        public Task<Card?> FindFireCardAsync(Guid cardId, CancellationToken ct) => throw new NotSupportedException();
        public Task<Card?> FindCardActionTargetAsync(Guid cardId, CancellationToken ct) => throw new NotSupportedException();
        public Task<Card?> FindPreviewCardAsync(Guid cardId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SchedulePreviousFire?> FindPreviousTaskAsync(Guid id, int fireNumber, CancellationToken ct) => throw new NotSupportedException();
        public Task<SchedulePreviousFire?> FindPreviousReviewRunAsync(Guid id, int fireNumber, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<Guid>> ListIdsAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<List<Guid>> FindExtraFireIdsAsync(Guid id, int keep, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> DeleteFiresAsync(List<Guid> extra, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<Schedule>> ListAsync(Guid? agentId, Guid? cardId, Guid? boardId, bool? enabled, CancellationToken ct) => throw new NotSupportedException();
        public Task<ScheduleTargets?> FindTargetsAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> DeleteAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task ReloadAsync(Schedule row, CancellationToken ct) => throw new NotSupportedException();
        public Task<AgentKind?> FindAgentKindAsync(Guid agentId, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> IsKeepSixAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> CountActiveBoardSessionsAsync(Guid boardId, SessionStatus[] activeStatuses, CancellationToken ct) => throw new NotSupportedException();
        public Task<ModelAvailabilityHold?> FindActiveHoldAsync(AgentKind k, DateTime now, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> IsSessionWorkingAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<Agent> ResolveStandingAgentAsync(string reference, string field, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<Schedule>> ListEventSchedulesAsync(IReadOnlyCollection<ScheduleTriggerEvent> kinds, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> ArmAsync(Guid id, DateTime now, string eventJson, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> HadActivitySinceAsync(Guid sessionId, DateTime since, CancellationToken ct) => throw new NotSupportedException();
        public Task<DateTime?> FindPreviousClaimedAtAsync(Guid id, int fireNumber, CancellationToken ct) => throw new NotSupportedException();
        public Task<SchedulePreviousFire?> FindPreviousMessageAsync(Guid id, int fireNumber, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> IsMessagePendingAsync(Guid messageId, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<ScheduleCreatorEnd>> ListEndedCreatorsAsync(DateTime now, CancellationToken ct) => throw new NotSupportedException();
        public Task<Agent?> FindAgentBySessionAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<HashSet<Guid>> ListDelegateAgentIdsAsync(Guid? taskId, Guid? sessionId, CancellationToken ct) => throw new NotSupportedException();
    }
}
