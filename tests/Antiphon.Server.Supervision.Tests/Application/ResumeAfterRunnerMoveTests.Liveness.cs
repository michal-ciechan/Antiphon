using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2787. The row of an earlier conversation says Stopped, but its process can still live on the runner that
/// recorded it. A new process for the agent starts only when that runner says the old one is gone, when the end is
/// already proved, or when the caller accepts the risk by name.
/// </summary>
public sealed partial class ResumeAfterRunnerMoveTests
{
    private const string Alive = "standing_resume_target_active";
    private const string NoAnswer = "standing_resume_runner_unavailable";
    private const string Unverified = "standing_resume_runner_unverified";
    private static readonly StartAgentRequest Fresh = new(Fresh: true);
    private static readonly StartAgentRequest Accept = new(Fresh: true, AcceptUnverifiedRunner: true);

    [Test]
    [Arguments(A, B, "Running")]
    [Arguments(A, B, "Starting")]
    [Arguments(A, Desktop, "Running")]
    [Arguments(A, A, "Running")]
    [Arguments(Desktop, B, "Running")]
    public async Task A_process_that_lives_on_the_old_runner_stops_a_fresh_start(string from, string to, string status)
    {
        await using var w = await World.CreateAsync(pinned: false, recorded: from, current: to);
        w.Directory.Lists(from, w.SessionId, status);

        foreach (var request in new[] { Fresh, Accept })
        {
            var refused = (await w.TryStartAsync(request)).ShouldBeAssignableTo<ConflictException>()!;

            refused.Code.ShouldBe(Alive);
            if (from == Desktop)
                continue;
            refused.Message.ShouldContain($"'{from}'");
            refused.Message.ShouldContain($"POST /api/sessions/{w.SessionId:D}/kill");
        }
        w.Launches.ShouldBeEmpty();
        await using (var db = w.Db())
        {
            (await db.Agents.SingleAsync()).PersistentSessionId.ShouldBe(w.SessionId.ToString("D"));
            (await db.AgentSessions.CountAsync()).ShouldBe(1);
        }

        w.Directory.Lists(from, w.SessionId, "Exited");
        (await w.TryStartAsync(Fresh)).ShouldBeNull();
        w.Launches.ShouldBe([w.Expected(to)]);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task An_older_conversation_that_still_lives_remotely_stops_a_start_too(bool fresh)
    {
        await using var w = await World.CreateAsync(pinned: false, recorded: B, current: B);
        var older = await w.AddEarlierAsync(A, SessionStatus.Failed);
        w.Directory.Lists(A, older);

        var refused = (await w.TryStartAsync(new(Fresh: fresh))).ShouldBeAssignableTo<ConflictException>()!;

        refused.Code.ShouldBe(Alive);
        refused.Message.ShouldContain(older.ToString("D"));
        w.Launches.ShouldBeEmpty();
    }

    [Test]
    [Arguments("unavailable")]
    [Arguments("silent")]
    [Arguments("throws")]
    public async Task An_old_runner_that_does_not_answer_holds_the_start_until_the_risk_is_accepted(string how)
    {
        await using var w = await World.CreateAsync(pinned: false, recorded: A, current: B);
        if (how == "unavailable")
            w.Directory.Unavailable(A);
        else
            w.Directory.Answers[A] = how == "silent"
                ? () => new TaskCompletionSource<RunnerInventory>().Task
                : () => throw new InvalidOperationException("broken pipe");
        var limit = TimeSpan.FromMilliseconds(how == "silent" ? 200 : 5000);
        var clock = Stopwatch.StartNew();

        var refused = (await w.TryStartAsync(Fresh, limit)).ShouldBeOfType<ServiceUnavailableException>();

        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(4));
        refused.Code.ShouldBe(NoAnswer);
        new RestartFailurePolicy().Classify(refused).ShouldBe(RestartFailureKind.Infrastructure);
        refused.Message.ShouldContain($"'{A}'");
        refused.Message.ShouldContain("both may work at the same time");
        refused.Message.ShouldContain("operator token");
        w.Launches.ShouldBeEmpty();
        await using (var db = w.Db())
            (await db.AgentIncidents.CountAsync(i => i.Kind == AgentIncidentKind.RunnerSlotReleaseIntent)).ShouldBe(0);

        (await w.TryStartAsync(Accept, limit)).ShouldBeNull();
        w.Launches.ShouldBe([w.Expected(B)]);
        await ShouldOweOneStopAsync(w);
    }

    [Test]
    public async Task The_old_process_is_stopped_when_its_runner_comes_back_after_an_accepted_start()
    {
        await using var w = await World.CreateAsync(pinned: false, recorded: A, current: B);
        w.Directory.Unavailable(A);
        (await w.TryStartAsync(Accept)).ShouldBeNull();
        w.Directory.Lists(A, w.SessionId);
        await w.StopCurrentAsync();

        (await w.TryStartAsync(Fresh)).ShouldBeAssignableTo<ConflictException>()!.Code.ShouldBe(Alive);
        await ReconcileAsync(w);

        var generation = await GenerationAsync(w);
        w.Directory.Kills.ShouldBe([$"{A} {w.SessionId:D} {generation:O}"]);
        w.Directory.Lists(A, w.SessionId, "Exited");
        (await w.TryStartAsync(Fresh)).ShouldBeNull();
        w.Launches.Count.ShouldBe(2);
    }

    /// <summary>Once the pointer has moved on, a start was accepted or proved; the old runner's silence is no new question.</summary>
    [Test]
    public async Task An_older_conversation_on_a_silent_runner_holds_nothing()
    {
        await using var w = await World.CreateAsync(pinned: false, recorded: B, current: B);
        await w.AddEarlierAsync(A, SessionStatus.Failed);
        w.Directory.Unavailable(A);

        (await w.TryStartAsync(new())).ShouldBeNull();

        w.Launches.ShouldBe([w.Expected(B)]);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_runner_that_left_the_configuration_needs_the_accepted_risk(bool retiredWithoutAnswer)
    {
        await using var w = await World.CreateAsync(pinned: false, recorded: A, current: B);
        w.Directory.Unavailable(A);
        if (retiredWithoutAnswer)
            await RetireAsync(w, "idle_disconnected");
        else
            w.EnableRunner(A, false);

        var refused = (await w.TryStartAsync(Fresh)).ShouldBeOfType<ConflictException>();

        refused.Code.ShouldBe(Unverified);
        refused.Message.ShouldContain(retiredWithoutAnswer ? "is retired" : "is no longer configured");
        refused.Message.ShouldContain("both may work at the same time");
        w.Launches.ShouldBeEmpty();
        (await w.TryStartAsync(Accept)).ShouldBeNull();
        w.Launches.ShouldBe([w.Expected(B)]);
        await ShouldOweOneStopAsync(w);
    }

    /// <summary>
    /// A drained and retired runner must not hold an agent whose conversation ended there. The proof outlives the
    /// incidents, which are pruned, and the runner's own entry in the configuration.
    /// </summary>
    [Test]
    [Arguments("exit-code")]
    [Arguments("exit-signal")]
    [Arguments("runner-unknown")]
    [Arguments("kill-missing")]
    [Arguments("force-retired")]
    [Arguments("retired-idle")]
    [Arguments("ordinary-stop")]
    [Arguments("launch-cancelled")]
    [Arguments("owed-stop-done")]
    [Arguments("slot-released")]
    [Arguments("vanished")]
    [Arguments("intent-closed")]
    public async Task A_conversation_that_ended_properly_never_holds_the_agent(string proof)
    {
        await using var w = await World.CreateAsync(pinned: false, recorded: A, current: B);
        await w.EditSessionAsync(s =>
        {
            s.ExitCode = proof == "exit-code" ? 0 : null;
            s.ExitSignal = proof == "exit-signal" ? 9 : null;
            s.Status = proof switch
            {
                "ordinary-stop" or "vanished" => SessionStatus.Running,
                "launch-cancelled" => SessionStatus.Starting,
                _ => SessionStatus.Failed,
            };
            s.FailureReason = proof switch
            {
                "runner-unknown" => SessionReconciliationService.RunnerUnknownSessionReason,
                "kill-missing" => AgentSessionService.MissingRuntimeReason,
                "force-retired" => $"runner {A} retired by operator: upgrade",
                "owed-stop-done" => "the launch failed",
                _ => null,
            };
        });
        if (proof == "retired-idle")
            await RetireAsync(w, "idle");
        if (proof is "ordinary-stop" or "launch-cancelled")
        {
            w.Directory.Lists(A, w.SessionId);
            await KillAsync(w);
        }
        if (proof is "owed-stop-done" or "intent-closed")
            await OweStopAsync(w);
        if (proof == "owed-stop-done")
            await ReconcileAsync(w);
        await using (var db = w.Db())
        {
            var store = new RunnerSlotStore(db);
            if (proof == "slot-released")
            {
                w.Directory.Lists(A, w.SessionId, generation: await GenerationAsync(w));
                await RunnerSlotService.ReleaseAsync(w.Directory, store, new EfUnitOfWork(db), A, w.SessionId, "stuck", default);
            }
            if (proof == "vanished")
                (await w.Harness.Provider.GetRequiredService<AgentSessionRuntime>().ObserveExitAsync(
                    new SessionRunnerExitedEvent(w.SessionId, null, AgentExitReason.Unknown, 0, await GenerationAsync(w)), default))
                    .ShouldBe(SessionExitDisposition.Applied);
            if (proof == "intent-closed")
                await RunnerSlotService.CloseIntentAsync(store, (await db.AgentIncidents.SingleAsync()).Id, "operator",
                    "the host was wiped", TimeProvider.System, default);
            await db.AgentIncidents.ExecuteDeleteAsync();
            if (proof == "owed-stop-done")
                (await db.AgentSessions.SingleAsync()).FailureReason!.ShouldStartWith("the launch failed ");
        }
        w.Directory.Unavailable(A);
        w.EnableRunner(A, false);
        w.Directory.Asked.Clear();

        (await w.TryStartAsync(Fresh)).ShouldBeNull();

        w.Launches.ShouldBe([w.Expected(B)]);
        if (proof is "exit-code" or "exit-signal" or "ordinary-stop" or "launch-cancelled" or "owed-stop-done" or "slot-released" or "vanished")
            w.Directory.Asked.ShouldNotContain(A);
    }

    /// <summary>An end is proved for the generation it was observed on, not for one that ran afterwards.</summary>
    [Test]
    [Arguments("retired")]
    [Arguments("owed-stop-done")]
    public async Task The_end_of_an_earlier_generation_proves_nothing_about_a_later_one(string proof)
    {
        await using var w = await World.CreateAsync(pinned: false, recorded: A, current: B);
        if (proof == "retired")
            await RetireAsync(w, "idle");
        else
            await OweStopAsync(w);
        await w.EditSessionAsync(s => s.StartedAt = SessionGeneration.Next(DateTime.UtcNow, DateTime.UtcNow.AddSeconds(1)));
        if (proof != "retired")
            await ReconcileAsync(w);
        w.Directory.Unavailable(A);
        w.EnableRunner(A, false);

        (await w.TryStartAsync(Fresh)).ShouldBeOfType<ConflictException>().Code.ShouldBe(Unverified);

        w.Launches.ShouldBeEmpty();
    }

    /// <summary>A runner that held nothing answers a release too, also while a launch is still in its probes.</summary>
    [Test]
    [Arguments("the same", true)]
    [Arguments("another", false)]
    [Arguments("none", false)]
    public async Task A_slot_release_proves_the_end_of_the_generation_that_the_runner_held(string held, bool proved)
    {
        await using var w = await World.CreateAsync(pinned: false, recorded: A, current: B);
        var generation = await GenerationAsync(w);
        if (held != "none")
            w.Directory.Lists(A, w.SessionId, generation: held == "another" ? generation.AddMinutes(-5) : generation);

        await using (var db = w.Db())
            await RunnerSlotService.ReleaseAsync(w.Directory, new RunnerSlotStore(db), new EfUnitOfWork(db), A, w.SessionId, "stuck", default);

        await using var after = w.Db();
        ((await after.AgentSessions.SingleAsync()).FailureReason?.EndsWith(SessionEndProof.Runner) == true).ShouldBe(proved);
    }

    /// <summary>The runner lists an exit whose event was missed; it forgets that one too.</summary>
    [Test]
    [Arguments(AgentExitReason.Unknown, null, true)]
    [Arguments(AgentExitReason.HerdrPaneLeftOpen, null, false)]
    [Arguments(AgentExitReason.HerdrDetached, null, false)]
    [Arguments(AgentExitReason.ProcessExited, 1, false)]
    public async Task A_listed_exit_without_code_or_signal_is_recorded_as_a_confirmed_end(
        AgentExitReason reason, int? code, bool recorded)
    {
        await using var w = await World.CreateAsync(pinned: false, recorded: A, current: B);
        await w.EditSessionAsync(s => (s.Status, s.FailureReason, s.ExitCode, s.ExitSignal) = (SessionStatus.Running, null, null, null));
        w.Directory.Answers[A] = await ExitedAsync(w, reason, code);

        await using (var scope = w.Harness.Provider.CreateAsyncScope())
        await using (var db = w.Db())
            await new SessionReconciliationService(
                new SessionReconciliationStore(db), new EfUnitOfWork(db), new EfRowLocks(db),
                HerdrLane.ForContext(new HerdrLaneStore(db)), w.Directory.Local,
                scope.ServiceProvider.GetRequiredService<IEventBus>(), scope.ServiceProvider.GetRequiredService<IAlertService>(),
                new RunnerReachabilityState(), new SessionReAdoptionState(), new SessionGenerationCompatState(),
                new PtyHostCensusProbe(), new PtyHostCensusAlertState(),
                Options.Create(new SessionReconciliationSettings { CensusAlertEnabled = false }), TimeProvider.System,
                NullLogger<SessionReconciliationService>.Instance, w.Harness.LaunchQueue, w.Directory).ScanAsync(default);

        await using var after = w.Db();
        var row = await after.AgentSessions.SingleAsync();
        row.EndedAt.ShouldNotBeNull();
        row.Status.ShouldNotBe(SessionStatus.Running);
        (row.FailureReason?.EndsWith(SessionEndProof.Runner) == true).ShouldBe(recorded);
    }

    private static async Task<Func<Task<RunnerInventory>>> ExitedAsync(World w, AgentExitReason reason, int? code)
    {
        var generation = await GenerationAsync(w);
        return () => Task.FromResult<RunnerInventory>(new RunnerInventory.Available(
            [new(w.SessionId, 1, generation, "Exited", code, reason, 0) { AcceptedStartedAt = generation }]));
    }

    /// <summary>The answer of a release was lost. The list then cannot speak for a launch that has not reached it.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_release_finished_from_the_list_neither_proves_an_end_nor_closes_a_later_launch(bool resumed)
    {
        await using var w = await World.CreateAsync(pinned: false, recorded: A, current: B);
        await LoseReleaseAnswerAsync(w);
        if (resumed)
            await RelaunchAsync(w, SessionStatus.Starting);

        await ReconcileAsync(w);

        await using (var db = w.Db())
        {
            (await db.AgentIncidents.CountAsync(i => i.Kind == AgentIncidentKind.RunnerSlotForceReleased)).ShouldBe(1);
            var row = await db.AgentSessions.SingleAsync();
            row.Status.ShouldBe(resumed ? SessionStatus.Starting : SessionStatus.Stopped);
            row.FailureReason.ShouldBeNull();
        }
        if (!resumed)
            w.Directory.Unavailable(A);
        (await w.TryStartAsync(Fresh)).ShouldNotBeNull();
        w.Launches.ShouldBeEmpty();
    }

    [Test]
    public async Task A_relaunch_during_the_audit_of_a_release_keeps_a_clean_row()
    {
        await using var w = await World.CreateAsync(pinned: false, recorded: A, current: B);
        await LoseReleaseAnswerAsync(w);
        await using (var db = w.Db())
            await RunnerSlotService.ReconcilePendingReleasesAsync(w.Directory, new RunnerSlotStore(db),
                new BeforeSave(new EfUnitOfWork(db), () => RelaunchAsync(w, SessionStatus.Running)), default);

        await using var after = w.Db();
        (await after.AgentIncidents.CountAsync(i => i.Kind == AgentIncidentKind.RunnerSlotForceReleased)).ShouldBe(1);
        var row = await after.AgentSessions.SingleAsync();
        row.Status.ShouldBe(SessionStatus.Running);
        row.FailureReason.ShouldBeNull();
    }

    private static async Task LoseReleaseAnswerAsync(World w)
    {
        await w.EditSessionAsync(s => (s.Status, s.FailureReason) = (SessionStatus.Stopped, null));
        w.Directory.Lists(A, w.SessionId, generation: await GenerationAsync(w));
        w.Directory.LoseReleaseAnswer(A);
        await using var db = w.Db();
        await Should.ThrowAsync<TimeoutException>(() => RunnerSlotService.ReleaseAsync(
            w.Directory, new RunnerSlotStore(db), new EfUnitOfWork(db), A, w.SessionId, "stuck", default));
    }

    private static Task RelaunchAsync(World w, SessionStatus status) => w.EditSessionAsync(s =>
    {
        (s.Status, s.FailureReason, s.EndedAt) = (status, null, null);
        s.StartedAt = SessionGeneration.Next(s.StartedAt, DateTime.UtcNow.AddSeconds(1));
    });

    private sealed class BeforeSave(IUnitOfWork inner, Func<Task> act) : IUnitOfWork
    {
        public bool InTransaction => inner.InTransaction;
        public Task<ITransactionScope> BeginAsync(CancellationToken ct, System.Data.IsolationLevel? isolation = null, bool joinExisting = true) =>
            inner.BeginAsync(ct, isolation, joinExisting);
        public async Task SaveAsync(CancellationToken ct)
        {
            await act();
            await inner.SaveAsync(ct);
        }
        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) =>
            inner.TrySaveAsync(ct, captureConcurrencyConflict);
        public void Discard() => inner.Discard();
    }

    /// <summary>The kill by id stops the generation of the row, so another one needs the release of its slot.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task The_named_route_stops_the_process_that_lives(bool sameGeneration)
    {
        await using var w = await World.CreateAsync(pinned: false, recorded: A, current: B);
        var generation = await GenerationAsync(w);
        w.Directory.Lists(A, w.SessionId, generation: sameGeneration ? generation : generation.AddMinutes(-5));
        var release = $"POST /api/session-runners/{A}/slots/{w.SessionId:D}/release";

        var refused = (await w.TryStartAsync(Fresh)).ShouldBeAssignableTo<ConflictException>()!;

        refused.Code.ShouldBe(Alive);
        refused.Message.Contains(release).ShouldBe(!sameGeneration);
        if (sameGeneration)
        {
            refused.Message.ShouldContain($"POST /api/sessions/{w.SessionId:D}/kill");
            await KillAsync(w);
        }
        else
        {
            refused.Message.ShouldContain("operator token");
            await using var db = w.Db();
            await RunnerSlotService.ReleaseAsync(w.Directory, new RunnerSlotStore(db), new EfUnitOfWork(db), A, w.SessionId, "stuck", default);
        }
        (await w.TryStartAsync(Fresh)).ShouldBeNull();
        w.Launches.ShouldBe([w.Expected(B)]);
    }

    /// <summary>Every body that a refusal names is sent as it is written: the first when the old process is proved gone, the last to accept.</summary>
    [Test]
    [Arguments("fresh", true, true)]
    [Arguments("fresh", false, true)]
    [Arguments("fresh", true, false)]
    [Arguments("fresh", false, false)]
    [Arguments("plain", true, true)]
    [Arguments("plain", false, true)]
    [Arguments("plain", true, false)]
    [Arguments("plain", false, false)]
    [Arguments("selected", false, true)]
    [Arguments("selected", false, false)]
    public async Task The_advice_of_a_refusal_works_when_it_is_followed_literally(string how, bool configured, bool accept)
    {
        var current = how == "plain" ? Desktop : B;
        await using var w = await World.CreateAsync(pinned: false, recorded: A, current: current,
            kind: how == "plain" ? AgentKind.Codex : null);
        var older = how == "selected" ? await w.AddEarlierAsync(B, SessionStatus.Stopped) : Guid.Empty;
        w.Directory.Unavailable(A);
        w.EnableRunner(A, configured);
        var first = how switch { "plain" => new StartAgentRequest(), "selected" => new(ResumeSessionId: older), _ => Fresh };

        var refused = (await w.TryStartAsync(first)).ShouldBeAssignableTo<HttpException>()!;

        refused.Code.ShouldBe(configured ? NoAnswer : how == "plain" ? StandingContinuityState.HeldCode : Unverified);
        refused.Message.ShouldContain("make sure on that host that the process is gone");
        refused.Message.ShouldContain($"POST /api/agents/{w.AgentId:D}/start");
        var bodies = Regex.Matches(refused.Message, "[{][^}]*[}]").Select(m =>
            JsonSerializer.Deserialize<StartAgentRequest>(m.Value, JsonSerializerOptions.Web)!).ToArray();
        bodies.Length.ShouldBe(2);
        bodies[0].AcceptUnverifiedRunner.ShouldBeFalse();
        bodies[1].AcceptUnverifiedRunner.ShouldBeTrue();
        if (!accept)
        {
            w.EnableRunner(A, true);
            w.Directory.Answers.Clear();
        }

        (await w.TryStartAsync(bodies[accept ? 1 : 0])).ShouldBeNull();

        w.Launches.ShouldBe([w.Expected(current)]);
        await using var db = w.Db();
        ((await db.Agents.SingleAsync()).PersistentSessionId == older.ToString("D")).ShouldBe(how == "selected");
    }

    /// <summary>A launch in its sign-in probes is not listed yet (CARD-0683); the stop that is owed for it says so.</summary>
    [Test]
    public async Task A_launch_whose_stop_is_still_owed_counts_as_alive_although_the_runner_does_not_list_it()
    {
        await using var w = await World.CreateAsync(pinned: false, recorded: A, current: B);
        await OweStopAsync(w);

        var refused = (await w.TryStartAsync(Fresh)).ShouldBeOfType<ServiceUnavailableException>();

        refused.Code.ShouldBe(NoAnswer);
        refused.Message.ShouldContain("stop");
        w.Launches.ShouldBeEmpty();
        await ReconcileAsync(w);
        (await w.TryStartAsync(Fresh)).ShouldBeNull();
        w.Launches.ShouldBe([w.Expected(B)]);
    }

    [Test]
    [Arguments(Desktop, false)]
    [Arguments(B, false)]
    [Arguments(B, true)]
    public async Task An_ordinary_start_asks_no_remote_runner(string runner, bool fresh)
    {
        await using var w = await World.CreateAsync(pinned: false, recorded: runner, current: runner);
        await w.EditSessionAsync(s => s.ExitCode = fresh ? 0 : null);

        (await w.TryStartAsync(new(Fresh: fresh))).ShouldBeNull();

        w.Launches.ShouldBe([w.Expected(runner)]);
        // The returned agent detail reads the new session's own runner once; the start itself adds nothing.
        w.Directory.Asked.ShouldBe(runner == Desktop ? [] : [runner]);
    }

    [Test]
    public async Task Two_starts_at_once_give_one_process()
    {
        await using var w = await World.CreateAsync(pinned: false, recorded: A, current: B);

        var refusals = await Task.WhenAll(w.TryStartAsync(Fresh), w.TryStartAsync(Fresh));

        refusals.Count(r => r is null).ShouldBe(1);
        w.Launches.ShouldBe([w.Expected(B)]);
        await using var db = w.Db();
        (await db.AgentSessions.CountAsync()).ShouldBe(2);
    }

    /// <summary>The answer belongs to the generation that was asked about, not to one that started meanwhile.</summary>
    [Test]
    public async Task A_conversation_that_ran_again_while_its_runner_was_asked_is_not_judged_by_the_old_answer()
    {
        await using var w = await World.CreateAsync(pinned: false, recorded: A, current: B);
        w.Directory.Answers[A] = async () =>
        {
            await w.EditSessionAsync(s => s.StartedAt = SessionGeneration.Next(s.StartedAt, DateTime.UtcNow));
            return new RunnerInventory.Available([]);
        };

        (await w.TryStartAsync(Fresh)).ShouldBeOfType<EarlierSessionConflictException>().Code.ShouldBe("standing_resume_current_changed");

        w.Launches.ShouldBeEmpty();
    }

    /// <summary>
    /// No loop. A runner-bound agent cannot be AlwaysOn, so automatic recovery runs on the desktop, and an old
    /// runner that is silent or gone becomes one durable decision.
    /// </summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Automatic_recovery_stops_at_an_old_runner_that_cannot_answer(bool configured)
    {
        await using var w = await World.CreateAsync(pinned: false, recorded: A, current: Desktop, alwaysOn: true, resumeFailures: 3);
        w.Directory.Unavailable(A);
        w.EnableRunner(A, configured);

        for (var i = 0; i < 4; i++)
            await w.TickUntilDueAsync();

        w.Launches.ShouldBeEmpty();
        await using (var db = w.Db())
        {
            var state = await db.AgentSupervisionStates.SingleAsync();
            state.ContinuityReason.ShouldBe(StandingContinuityReason.AutomaticFreshRefused);
            state.NextRestartAt.ShouldBeNull();
            state.AutomaticFreshConsumed.ShouldBeFalse();
            (await db.AgentIncidents.CountAsync(i => i.Kind == AgentIncidentKind.StartFailure)).ShouldBe(0);
        }
        (await w.TryStartAsync(Accept)).ShouldBeNull();
        w.Launches.ShouldBe([w.Expected(Desktop)]);
    }

    /// <summary>The refusal is no failed resume: however long it lasts, the agent starts by itself once it is over.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Automatic_recovery_goes_on_by_itself_when_the_old_process_is_gone_or_its_runner_answers(bool alive)
    {
        await using var w = await World.CreateAsync(pinned: false, recorded: alive ? Desktop : A, current: Desktop, alwaysOn: true,
            kind: alive ? null : AgentKind.Codex);
        if (alive)
            w.Directory.Lists(A, await w.AddEarlierAsync(A, SessionStatus.Failed));
        else
            w.Directory.Unavailable(A);

        await TickDailyAsync(w, 12);

        w.Launches.ShouldBeEmpty();
        await using (var db = w.Db())
        {
            var state = await db.AgentSupervisionStates.SingleAsync();
            state.ContinuityHeldAt.ShouldBeNull();
            // The seeded end of the conversation is one; no refusal added to it.
            state.ContinuityResumeFailures.ShouldBeLessThanOrEqualTo(1);
            state.RestartBackoffFailures.ShouldBeGreaterThan(5);
        }

        w.Directory.Answers.Clear();
        await TickDailyAsync(w, 2);
        w.Launches.ShouldBe([w.Expected(Desktop)]);
    }

    /// <summary>The local check stays with the conversations of this start; an older local process is the reconciler's.</summary>
    [Test]
    public async Task An_older_process_on_the_desktop_does_not_hold_the_agent()
    {
        await using var w = await World.CreateAsync(pinned: false, recorded: Desktop, current: Desktop, alwaysOn: true);
        w.Directory.Lists(Desktop, await w.AddEarlierAsync(Desktop, SessionStatus.Running));

        await w.TickUntilDueAsync();

        w.Launches.ShouldBe([w.Expected(Desktop)]);
    }

    /// <summary>A kind without native resume opens a new conversation on a plain start, so that start must hold as well.</summary>
    [Test]
    public async Task A_plain_start_that_would_replace_the_conversation_becomes_a_durable_decision()
    {
        await using var w = await World.CreateAsync(pinned: false, recorded: A, current: Desktop, kind: AgentKind.Codex);
        w.Directory.Unavailable(A);
        w.EnableRunner(A, false);

        var held = (await w.TryStartAsync(new())).ShouldBeOfType<ConflictException>();

        held.Code.ShouldBe(StandingContinuityState.HeldCode);
        held.Message.ShouldContain("is no longer configured");
        w.Launches.ShouldBeEmpty();
        await using var db = w.Db();
        var state = await db.AgentSupervisionStates.SingleAsync();
        state.ContinuityReason.ShouldBe(StandingContinuityReason.TargetIncompatible);
        state.ContinuityEvidence.ShouldContain("{\"fresh\":true,\"acceptUnverifiedRunner\":true}");
    }

    [Test]
    public async Task Automatic_recovery_cannot_accept_the_risk()
    {
        await using var w = await World.CreateAsync(pinned: false, recorded: A, current: B);
        await using var scope = w.Harness.Provider.CreateAsyncScope();

        (await Should.ThrowAsync<ConflictException>(() => scope.ServiceProvider.GetRequiredService<AgentControlService>()
            .StartAsync(w.AgentId, new(AcceptUnverifiedRunner: true), default, automatic: true)))
            .Code.ShouldBe("standing_recovery_operator_required");
    }

    [Test]
    [Arguments("alive")]
    [Arguments("inspect-refused")]
    [Arguments("attach-failed")]
    [Arguments("accepted")]
    public async Task Only_an_attached_pane_owes_the_old_process_a_stop(string how)
    {
        // The routing client has no pane calls, so an attach needs the desktop client itself.
        await using var w = await World.CreateAsync(pinned: false, recorded: A, current: Desktop, routed: false);
        await using (var db = w.Db())
            await db.Agents.ExecuteUpdateAsync(u => u.SetProperty(a => a.SessionBackend, SessionBackend.Herdr));
        w.Directory.Unavailable(A);
        if (how == "alive")
            w.Directory.Lists(A, w.SessionId);
        w.Directory.Pane(how == "inspect-refused" ? "grok" : "claude", attachFails: how == "attach-failed");
        await using var scope = w.Harness.Provider.CreateAsyncScope();
        var control = scope.ServiceProvider.GetRequiredService<AgentControlService>();
        Task Attach(bool accept) => control.AttachPaneAsync(w.AgentId, new("pane-1", accept), default);

        if (how == "alive")
            (await Should.ThrowAsync<ConflictException>(() => Attach(true))).Code.ShouldBe(Alive);
        else
        {
            var refused = await Should.ThrowAsync<ServiceUnavailableException>(() => Attach(false));
            refused.Message.ShouldContain($"POST /api/agents/{w.AgentId:D}/attach-herdr");
            refused.Message.ShouldContain("{\"paneId\":\"pane-1\",\"acceptUnverifiedRunner\":true}");
            if (how == "accepted")
                await Attach(true);
            else
                await Should.ThrowAsync<ConflictException>(() => Attach(true));
        }

        await ShouldOweAStopOnlyWithTheNewPointerAsync(w, how == "accepted");
    }

    [Test]
    [Arguments("alive")]
    [Arguments("spawn-refused")]
    [Arguments("accepted")]
    public async Task Only_a_started_card_owes_the_old_process_a_stop(string how)
    {
        await using var w = await World.CreateAsync(pinned: false, recorded: A, current: Desktop);
        await SeedCardAsync(w, activeColumn: how != "spawn-refused");
        w.Directory.Unavailable(A);
        if (how == "alive")
            w.Directory.Lists(A, w.SessionId);
        else
            (await w.TryStartAsync(new())).ShouldBeOfType<ServiceUnavailableException>().Code.ShouldBe(NoAnswer);

        var refusal = await w.TryStartAsync(Accept);

        if (how == "alive")
            refusal.ShouldBeAssignableTo<ConflictException>()!.Code.ShouldBe(Alive);
        else
            (refusal is null).ShouldBe(how == "accepted", refusal?.Message);
        await ShouldOweAStopOnlyWithTheNewPointerAsync(w, how == "accepted");
    }

    private static async Task SeedCardAsync(World w, bool activeColumn)
    {
        var now = DateTime.UtcNow;
        var project = new Project { Id = Guid.NewGuid(), Name = "c2787", LocalRepositoryPath = Path.GetTempPath(), CreatedAt = now };
        var board = new Board { Id = Guid.NewGuid(), ProjectId = project.Id, Name = "c2787", CreatedAt = now };
        var column = new BoardColumn
        {
            Id = Guid.NewGuid(), BoardId = board.Id, Name = "Doing", StateKey = "in-progress",
            CardStatus = CardStatus.InProgress, IsActive = activeColumn, CreatedAt = now, UpdatedAt = now,
        };
        await using var db = w.Db();
        db.AddRange(project, board, column, new Card
        {
            Id = Guid.NewGuid(), BoardId = board.Id, BoardColumnId = column.Id, Identifier = "C-2787", Title = "queued",
            Description = "work", Status = CardStatus.InProgress, AssignedAgentId = w.AgentId, AgentQueuePosition = 1,
            CreatedAt = now, UpdatedAt = now,
        });
        await db.SaveChangesAsync();
    }

    private static async Task ShouldOweAStopOnlyWithTheNewPointerAsync(World w, bool started)
    {
        await using (var db = w.Db())
        {
            ((await db.Agents.SingleAsync()).PersistentSessionId != w.SessionId.ToString("D")).ShouldBe(started);
            if (!started)
                (await db.AgentIncidents.CountAsync(i => i.Kind == AgentIncidentKind.RunnerSlotReleaseIntent)).ShouldBe(0);
        }
        if (started)
            await ShouldOweOneStopAsync(w);
    }

    private static async Task TickDailyAsync(World w, int days)
    {
        for (var i = 0; i < days; i++)
        {
            await w.Harness.Supervisor().TickAsync(default);
            w.Harness.Clock.Advance(TimeSpan.FromDays(2));
        }
        await w.IdleAsync();
    }

    private static async Task RetireAsync(World w, string reason)
    {
        await using var db = w.Db();
        db.SessionRunnerStates.Add(new SessionRunnerState
        {
            RunnerId = A, Draining = true, RetireWhenIdle = true, RetiredAt = DateTimeOffset.UtcNow, RetireReason = reason,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    private static async Task KillAsync(World w)
    {
        await using var scope = w.Harness.Provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AgentSessionService>()
            .KillAsync(w.SessionId, SessionTerminationSource.OperatorRequest, default);
    }

    private static async Task<DateTime> GenerationAsync(World w)
    {
        await using var db = w.Db();
        return SessionGeneration.Normalize((await db.AgentSessions.SingleAsync(s => s.Id == w.SessionId)).StartedAt);
    }

    private static async Task OweStopAsync(World w)
    {
        var generation = await GenerationAsync(w);
        await using var db = w.Db();
        await RunnerSlotService.RecordDeferredKillAsync(new RunnerSlotStore(db), new EfUnitOfWork(db), A, w.SessionId,
            generation, "failed remote launch", default);
    }

    private static async Task ReconcileAsync(World w)
    {
        await using var db = w.Db();
        await RunnerSlotService.ReconcilePendingReleasesAsync(w.Directory, new RunnerSlotStore(db), new EfUnitOfWork(db), default);
    }

    private static async Task ShouldOweOneStopAsync(World w)
    {
        var generation = await GenerationAsync(w);
        await using var db = w.Db();
        var owed = await db.AgentIncidents.SingleAsync(i => i.Kind == AgentIncidentKind.RunnerSlotReleaseIntent);
        owed.SessionId.ShouldBe(w.SessionId);
        owed.FailureReason.ShouldBe($"{RunnerSlotIntentMarkers.KillGeneration}{A}:{generation.Ticks}");
    }
}
