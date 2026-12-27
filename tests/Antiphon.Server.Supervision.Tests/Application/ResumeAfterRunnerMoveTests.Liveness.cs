using System.Diagnostics;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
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
            var refused = (await w.TryStartAsync(request)).ShouldBeOfType<ConflictException>();

            refused.Code.ShouldBe(Alive);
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
    [Arguments(A, true)]
    [Arguments(Desktop, true)]
    [Arguments(A, false)]
    public async Task An_older_conversation_that_still_lives_stops_a_start_too(string runner, bool fresh)
    {
        await using var w = await World.CreateAsync(pinned: false, recorded: B, current: B);
        var older = await w.AddEarlierAsync(runner, SessionStatus.Failed);
        w.Directory.Lists(runner, older);

        var refused = (await w.TryStartAsync(new(Fresh: fresh))).ShouldBeOfType<ConflictException>();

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
        refused.Message.ShouldContain("\"acceptUnverifiedRunner\":true");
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

        (await w.TryStartAsync(Fresh)).ShouldBeOfType<ConflictException>().Code.ShouldBe(Alive);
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
            w.Directory.States[A] = Retired("idle_disconnected");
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

    /// <summary>A drained and retired runner must not hold an agent whose conversation ended there.</summary>
    [Test]
    [Arguments("exit-code")]
    [Arguments("exit-signal")]
    [Arguments("runner-unknown")]
    [Arguments("kill-missing")]
    [Arguments("force-retired")]
    [Arguments("retired-idle")]
    [Arguments("owed-stop-done")]
    public async Task A_conversation_that_ended_properly_never_holds_the_agent(string proof)
    {
        await using var w = await World.CreateAsync(pinned: false, recorded: A, current: B);
        w.Directory.Unavailable(A);
        await w.EditSessionAsync(s =>
        {
            s.ExitCode = proof == "exit-code" ? 0 : null;
            s.ExitSignal = proof == "exit-signal" ? 9 : null;
            s.Status = SessionStatus.Failed;
            s.FailureReason = proof switch
            {
                "runner-unknown" => SessionReconciliationService.RunnerUnknownSessionReason,
                "kill-missing" => AgentSessionService.MissingRuntimeReason,
                "force-retired" => $"runner {A} retired by operator: upgrade",
                _ => null,
            };
        });
        if (proof == "retired-idle")
            w.Directory.States[A] = Retired("idle");
        if (proof == "owed-stop-done")
        {
            w.Directory.Lists(A, w.SessionId, "Exited");
            await OweStopAsync(w);
            await ReconcileAsync(w);
            w.Directory.Unavailable(A);
        }

        (await w.TryStartAsync(Fresh)).ShouldBeNull();

        w.Launches.ShouldBe([w.Expected(B)]);
        if (proof.StartsWith("exit", StringComparison.Ordinal))
            w.Directory.Asked.ShouldNotContain(A);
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

        (await w.TryStartAsync(Fresh)).ShouldBeOfType<ConflictException>().Code.ShouldBe("standing_resume_current_changed");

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

    [Test]
    public async Task Automatic_recovery_ends_in_a_hold_while_an_older_process_lives()
    {
        await using var w = await World.CreateAsync(pinned: false, recorded: Desktop, current: Desktop, alwaysOn: true);
        w.Directory.Lists(A, await w.AddEarlierAsync(A, SessionStatus.Failed));

        for (var i = 0; i < 12; i++)
        {
            await w.Harness.Supervisor().TickAsync(default);
            w.Harness.Clock.Advance(TimeSpan.FromHours(1));
        }

        w.Launches.ShouldBeEmpty();
        await using var db = w.Db();
        (await db.AgentSupervisionStates.SingleAsync()).ContinuityReason.ShouldBe(StandingContinuityReason.RepeatedResumeFailure);
        (await db.AgentIncidents.CountAsync(i => i.Kind == AgentIncidentKind.StartFailure)).ShouldBeLessThanOrEqualTo(5);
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
        state.ContinuityEvidence.ShouldContain("acceptUnverifiedRunner");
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
    public async Task Attaching_a_pane_is_refused_while_the_old_process_lives()
    {
        await using var w = await World.CreateAsync(pinned: false, recorded: A, current: Desktop);
        await using (var db = w.Db())
            await db.Agents.ExecuteUpdateAsync(u => u.SetProperty(a => a.SessionBackend, SessionBackend.Herdr));
        w.Directory.Lists(A, w.SessionId);
        await using var scope = w.Harness.Provider.CreateAsyncScope();

        (await Should.ThrowAsync<ConflictException>(() => scope.ServiceProvider.GetRequiredService<AgentControlService>()
            .AttachPaneAsync(w.AgentId, new("pane-1"), default))).Code.ShouldBe(Alive);
    }

    [Test]
    [Arguments(A)]
    [Arguments(Desktop)]
    public async Task A_card_start_is_refused_while_the_old_process_lives(string runner)
    {
        await using var w = await World.CreateAsync(pinned: false, recorded: runner, current: Desktop);
        var now = DateTime.UtcNow;
        var project = new Project { Id = Guid.NewGuid(), Name = "c2787", LocalRepositoryPath = Path.GetTempPath(), CreatedAt = now };
        var board = new Board { Id = Guid.NewGuid(), ProjectId = project.Id, Name = "c2787", CreatedAt = now };
        var column = new BoardColumn
        {
            Id = Guid.NewGuid(), BoardId = board.Id, Name = "Doing", StateKey = "in-progress",
            CardStatus = CardStatus.InProgress, IsActive = true, CreatedAt = now, UpdatedAt = now,
        };
        await using (var db = w.Db())
        {
            db.AddRange(project, board, column, new Card
            {
                Id = Guid.NewGuid(), BoardId = board.Id, BoardColumnId = column.Id, Identifier = "C-2787", Title = "queued",
                Description = "work", Status = CardStatus.InProgress, AssignedAgentId = w.AgentId, AgentQueuePosition = 1,
                CreatedAt = now, UpdatedAt = now,
            });
            await db.SaveChangesAsync();
        }
        w.Directory.Lists(runner, w.SessionId);

        (await w.TryStartAsync(new())).ShouldBeOfType<ConflictException>().Code.ShouldBe(Alive);

        await using var after = w.Db();
        (await after.AgentSessions.CountAsync()).ShouldBe(1);
        (await after.Cards.SingleAsync()).OwnerSessionId.ShouldBeNull();
    }

    private static RunnerState Retired(string reason) =>
        new(true, DateTimeOffset.UtcNow, "rollout", null, true, null, DateTimeOffset.UtcNow, reason);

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
