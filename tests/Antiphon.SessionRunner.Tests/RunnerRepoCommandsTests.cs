using System.Text.Json;
using Antiphon.RepoCommands;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// GitHub #257: the runner's side of Command schedules through the real <see cref="PhoneHomeCommandDispatcher"/>. Off by default (no
/// feature, the operations answer unsupported); once its operator opts in it advertises the feature and its repos, runs a start as a
/// background job keyed by the run id (a repeated start is the same run), refuses a repo it was not given, and keeps a result for the
/// server to collect until it expires. The executor is a fake: nothing runs.
/// </summary>
[Category("Unit")]
public sealed class RunnerRepoCommandsTests
{
    private const string Sha = "1111111111222222222233333333334444444444";

    [Test]
    public async Task A_runner_that_has_not_opted_in_advertises_nothing_and_refuses_the_operations(CancellationToken ct)
    {
        var commands = Commands(new RunnerScheduledCommandSettings { Repos = [new() { Repo = "acme/tools", Checkout = "/work/tools" }] });
        var dispatcher = Dispatcher(commands);
        (dispatcher.Capabilities().Features ?? []).ShouldNotContain(RunnerCapabilityFeatures.ScheduledCommandsV1);
        dispatcher.Capabilities().ScheduledCommandRepos.ShouldBeNull();

        var reply = await dispatcher.DispatchAsync(Start(Guid.NewGuid(), "acme/tools"), ct);
        (reply.Kind, reply.StatusCode, reply.ErrorCode).ShouldBe((PhoneHomeFrameKind.Error, 501, PhoneHomeProblemTypes.UnsupportedOperation));
        (await Dispatcher(null).DispatchAsync(Status(Guid.NewGuid()), ct)).StatusCode.ShouldBe(501);
    }

    [Test]
    public async Task An_opted_in_runner_runs_a_start_once_per_run_id_and_reports_it_when_done(CancellationToken ct)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var jobs = new List<RepoCommandJob>();
        var commands = Commands(Enabled(), async (job, token) =>
        {
            lock (jobs)
                jobs.Add(job);
            await gate.Task.WaitAsync(token);
            return new RepoCommandRun(job.Repo, job.Sha, job.Name, job.Where, 0, false, null, 1_200, "done", """{"status":"changed","summary":"new"}""",
                RepoCommandReport.TryParse("""{"status":"changed","summary":"new"}"""), "scripts/check.sh");
        }, tags: () => ["herdr", "scheduledCommandsV1"]);
        var dispatcher = Dispatcher(commands);
        var capabilities = dispatcher.Capabilities();
        (capabilities.Features ?? []).ShouldContain(RunnerCapabilityFeatures.ScheduledCommandsV1);
        capabilities.ScheduledCommandRepos.ShouldBe(["acme/tools"]);

        var runId = Guid.NewGuid();
        Read(await dispatcher.DispatchAsync(Start(runId, "acme/tools"), ct)).State.ShouldBe(PhoneHomeRepoCommandStatus.Running);
        Read(await dispatcher.DispatchAsync(Start(runId, "acme/tools"), ct)).State.ShouldBe(PhoneHomeRepoCommandStatus.Running);
        Read(await dispatcher.DispatchAsync(Status(runId), ct)).State.ShouldBe(PhoneHomeRepoCommandStatus.Running);

        gate.SetResult();
        PhoneHomeRepoCommandStatus done;
        do
        {
            await Task.Delay(10, ct);
            done = Read(await dispatcher.DispatchAsync(Status(runId), ct));
        }
        while (done.State == PhoneHomeRepoCommandStatus.Running);

        (done.State, done.ExitCode, done.LastLine, done.Display).ShouldBe((PhoneHomeRepoCommandStatus.Done, 0, """{"status":"changed","summary":"new"}""", "scripts/check.sh"));
        var job = jobs.ShouldHaveSingleItem("a repeated start is the same run");
        (job.Checkout, job.Where, job.Sha, job.Name).ShouldBe(("/work/tools", "win-1", Sha, "check"));
        job.Tags.ShouldBe(["herdr", "scheduledCommandsV1"]);
        Read(await dispatcher.DispatchAsync(Status(Guid.NewGuid()), ct)).State.ShouldBe(PhoneHomeRepoCommandStatus.Unknown);
    }

    [Test]
    public void A_repo_it_was_not_given_a_bad_request_and_a_full_runner_are_refused_without_running()
    {
        var ran = 0;
        var never = new TaskCompletionSource<RepoCommandRun>();
        var commands = Commands(Enabled(maxConcurrent: 1), (_, _) =>
        {
            Interlocked.Increment(ref ran);
            return never.Task;
        });

        Refused(commands.Start(new(Guid.NewGuid(), "acme/other", Sha, "check"))).ShouldContain("does not run commands of acme/other");
        Refused(commands.Start(new(Guid.NewGuid(), "acme/tools", "main", "check"))).ShouldContain("is not a commit SHA");
        Refused(commands.Start(new(Guid.NewGuid(), "acme/tools", Sha, "rm -rf"))).ShouldContain("is not a command name");
        Refused(commands.Start(new(Guid.NewGuid(), "acme/tools", Sha, "check", Version: 2))).ShouldContain("Unsupported request version 2");
        ran.ShouldBe(0);

        commands.Start(new(Guid.NewGuid(), "acme/tools", Sha, "check")).State.ShouldBe(PhoneHomeRepoCommandStatus.Running);
        Refused(commands.Start(new(Guid.NewGuid(), "acme/tools", Sha, "check"))).ShouldContain("MaxConcurrent");
        never.SetResult(RepoCommandRun.NotRun("acme/tools", Sha, "check", "win-1", "stopped"));
    }

    [Test]
    public async Task A_finished_result_is_kept_for_the_server_until_it_expires(CancellationToken ct)
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-14T06:00:00Z"));
        var settings = Enabled();
        settings.KeepResultsHours = 2;
        var commands = Commands(settings, (job, _) => Task.FromResult(RepoCommandRun.NotRun(job.Repo, job.Sha, job.Name, job.Where, "x")), time: time);
        var runId = Guid.NewGuid();
        commands.Start(new(runId, "acme/tools", Sha, "check"));
        await WaitDoneAsync(commands, runId, ct);

        time.Advance(TimeSpan.FromHours(1));
        commands.Status(runId).State.ShouldBe(PhoneHomeRepoCommandStatus.Done);
        time.Advance(TimeSpan.FromHours(2));
        commands.Status(runId).State.ShouldBe(PhoneHomeRepoCommandStatus.Unknown);
    }

    [Test]
    public async Task A_throwing_executor_is_a_failed_run_not_a_lost_one(CancellationToken ct)
    {
        var commands = Commands(Enabled(), (_, _) => throw new IOException("disk full"));
        var runId = Guid.NewGuid();
        commands.Start(new(runId, "acme/tools", Sha, "check"));
        (await WaitDoneAsync(commands, runId, ct)).Error!.ShouldContain("disk full");
    }

    private static async Task<PhoneHomeRepoCommandStatus> WaitDoneAsync(RunnerRepoCommands commands, Guid runId, CancellationToken ct)
    {
        while (true)
        {
            var status = commands.Status(runId);
            if (status.State != PhoneHomeRepoCommandStatus.Running)
                return status;
            await Task.Delay(10, ct);
        }
    }

    private static string Refused(PhoneHomeRepoCommandStatus status)
    {
        status.State.ShouldBe(PhoneHomeRepoCommandStatus.Done);
        return status.Error.ShouldNotBeNull();
    }

    [Test]
    public void A_commands_needs_meet_herdr_only_while_this_runners_herdr_is_on()
    {
        // GitHub #256: the phone-home surface lists pty-host only, so herdr comes from SessionRunner:Herdr:Enabled, the switch the
        // direct capabilities route advertises it from.
        var capabilities = new RunnerCapabilitiesDto("conpty", "auto", "test", false)
        {
            SessionBackends = [SessionBackends.PtyHost], Features = [RunnerCapabilityFeatures.ScheduledCommandsV1],
        };
        RunnerRepoCommands.CommandTags(capabilities, herdrEnabled: false).ShouldBe([RunnerCapabilityFeatures.ScheduledCommandsV1, SessionBackends.PtyHost]);
        RunnerRepoCommands.CommandTags(capabilities, herdrEnabled: true)
            .ShouldBe([RunnerCapabilityFeatures.ScheduledCommandsV1, SessionBackends.PtyHost, SessionBackends.Herdr]);
        RunnerRepoCommands.CommandTags(capabilities with { SessionBackends = [SessionBackends.PtyHost, SessionBackends.Herdr] }, herdrEnabled: true)
            .Count(tag => tag == SessionBackends.Herdr).ShouldBe(1);
    }

    private static RunnerScheduledCommandSettings Enabled(int maxConcurrent = 2) => new()
    {
        Enabled = true,
        MaxConcurrent = maxConcurrent,
        Repos = [new() { Repo = "acme/tools", Checkout = "/work/tools" }, new() { Repo = "acme/blank", Checkout = "" }],
    };

    private static RunnerRepoCommands Commands(RunnerScheduledCommandSettings settings,
        Func<RepoCommandJob, CancellationToken, Task<RepoCommandRun>>? execute = null, Func<IReadOnlyList<string>>? tags = null, TimeProvider? time = null) =>
        new(settings, "win-1", tags ?? (() => []), NullLogger.Instance, time,
            execute ?? ((_, _) => throw new InvalidOperationException("nothing should run")));

    private static PhoneHomeCommandDispatcher Dispatcher(RunnerRepoCommands? commands)
    {
        var scratch = Path.Combine(Path.GetTempPath(), "runner-repo-commands-" + Guid.NewGuid().ToString("N"));
        return new PhoneHomeCommandDispatcher(new C0824StoreRuntime(Guid.NewGuid()), new PhoneHomeSettings
        {
            Enabled = true, AllowedCwd = scratch.Replace('\\', '/'), Capacity = 2,
            CapacityStatePath = Path.Combine(scratch, "capacity"), StoreIdPath = Path.Combine(scratch, "runner-store-id"),
        }, repoCommands: commands);
    }

    private static PhoneHomeFrame Start(Guid runId, string repo) =>
        new(PhoneHomeFrameKind.Request, 1, Guid.NewGuid(), PhoneHomeOperation.RunRepoCommand,
            JsonSerializer.SerializeToElement(new PhoneHomeRunRepoCommandRequest(runId, repo, Sha, "check"), PhoneHomeFraming.Json));

    private static PhoneHomeFrame Status(Guid runId) =>
        new(PhoneHomeFrameKind.Request, 1, Guid.NewGuid(), PhoneHomeOperation.RepoCommandStatus,
            JsonSerializer.SerializeToElement(new PhoneHomeRepoCommandStatusRequest(runId), PhoneHomeFraming.Json));

    private static PhoneHomeRepoCommandStatus Read(PhoneHomeFrame frame)
    {
        frame.Kind.ShouldBe(PhoneHomeFrameKind.Result, frame.ErrorDetail);
        return frame.Payload!.Value.Deserialize<PhoneHomeRepoCommandStatus>(PhoneHomeFraming.Json)!;
    }
}
