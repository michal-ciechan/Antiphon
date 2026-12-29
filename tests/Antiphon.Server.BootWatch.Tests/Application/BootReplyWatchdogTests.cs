using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0312 S3 — the sweep that resolves the boot-reply watch — under CARD-1156's detection-only
/// policy (operator decision option A): a boot prompt the model never answered is recorded and
/// surfaced, and nothing on this path stops, restarts, latches or types into a session.
///
/// <para>The negative controls here are not edge cases; each is a mistake this repo has already
/// paid for. A periodic liveness probe was measured and deleted TWICE (the pong probe on
/// 2026-07-23 for spending model turns on healthy idle sessions, and a TUI echo probe on
/// 2026-07-20 for false-positive-killing them), so "a slow-but-alive boot is never touched" and
/// "an unarmed session is never judged" carry the weight here.</para>
///
/// <para><b>Three contracts are deliberately reversed by CARD-1156</b>, each under a comment that
/// says so: the CARD-0312 S4 stop of a hung standing session, the third-failure latch and the
/// disarm after a raise. They pinned the intervention policy the operator retired in favour of
/// the AGENTS.md rule that CARD-0079 is the only automatic stop of a Working session; each
/// replacement asserts the explicit negation plus a stronger positive (custody unchanged, the
/// versioned receipt present, the watch still armed).</para>
///
/// <para><c>NotInParallel</c> with no group key: the sweep is fleet-global against the shared test
/// Postgres, so it also walks every other suite's live sessions.</para>
/// </summary>
[Category("Integration")]
[NotInParallel]
public class BootReplyWatchdogTests
{
    private const int Deadline = 8;

    [Test]
    public async Task an_unanswered_standing_boot_raises_once_and_keeps_its_watch_for_escalation()
    {
        // P1's core. The prompt IS in the transcript — delivery is not the problem — and no
        // assistant, thinking, tool or turn-end row followed it.
        await using var scenario = new Scenario();
        await scenario.SeedAgentAsync(alwaysOn: true);
        await scenario.SeedPromptAsync(minutesAgo: 30);
        await scenario.ArmAsync();
        long? armedSequence;
        await using (var armed = CreateContext())
            armedSequence = (await armed.AgentSessions.SingleAsync(s => s.Id == scenario.SessionId)).BootPromptSequence;
        armedSequence.ShouldNotBeNull();

        (await scenario.SweepAsync()).ShouldBe(1);

        await using var verify = CreateContext();
        var incident = await verify.AgentIncidents.SingleAsync(
            i => i.SessionId == scenario.SessionId
                && i.Kind == AgentIncidentKind.LivenessProbeFailed);
        // CARD-1156: the first observation is 30 minutes after the prompt, past the 20-minute
        // operator due, so it is the operator stage alone (Error), never a burst of both stages.
        incident.Severity.ShouldBe(AlertSeverity.Error);
        incident.Message.ShouldContain("Boot prompt at sequence");
        incident.Message.ShouldContain("no qualifying model reply in");
        incident.Message.ShouldNotContain("no assistant, thinking, tool or turn-end row");
        incident.Message.ShouldNotContain("composer holds");
        incident.FailureReason.ShouldNotBeNull();
        incident.FailureReason.ShouldStartWith("standingBoot:v1;g=");

        // CARD-1156 reversal of "the watch is spent for this episode": a standing watch stays armed
        // after its receipt, so the operator stage can follow and a later model reply disarms it.
        // The persisted receipt, not a cleared watch, is what keeps the same silence from raising
        // twice.
        var session = await verify.AgentSessions.SingleAsync(s => s.Id == scenario.SessionId);
        session.BootReplyDueAt.ShouldNotBeNull("the standing watch stays armed for escalation");
        session.BootPromptSequence.ShouldBe(armedSequence, "the same prompt is still the watched one");
        (await scenario.SweepAsync()).ShouldBe(0, "a second tick must not raise the same episode again");
    }

    [Test]
    public async Task a_standing_boot_stall_is_detected_without_stopping_or_driving_the_restart_ladder()
    {
        // CARD-1156 DELIBERATE BEHAVIOUR CHANGE (operator decision: option A, detection only). This
        // test used to be a_standing_agent_goes_through_the_existing_restart_ladder and pinned the
        // CARD-0312 S4 intervention contract: the raise STOPPED the hung Running session
        // (Stopper.Killed == [SessionId]) and counted ConsecutiveFailures == 1 so the supervisor's
        // not-running branch would restart it. That stop had no Working check, so it could end a
        // Working session, contrary to the AGENTS.md rule that CARD-0079 is the only automatic stop
        // of a Working session. The reversal is the explicit negation (no stop, no supervision row
        // created) plus stronger positives (custody unchanged, the versioned receipt present).
        await using var scenario = new Scenario();
        await scenario.SeedAgentAsync(alwaysOn: true);
        await scenario.SeedPromptAsync(minutesAgo: 30);
        await scenario.ArmAsync();

        await scenario.SweepAsync();

        scenario.Stopper.Killed.ShouldBeEmpty("a boot stall is detection only; the session keeps its seat");
        await using var verify = CreateContext();
        (await verify.AgentSupervisionStates.SingleOrDefaultAsync(s => s.AgentId == scenario.AgentId))
            .ShouldBeNull("the sweep creates no supervision state: no failure count, no restart, no latch");
        var session = await verify.AgentSessions.SingleAsync(s => s.Id == scenario.SessionId);
        session.Status.ShouldBe(SessionStatus.Running);
        session.TerminationSource.ShouldBe(default(SessionTerminationSource));
        session.EndedAt.ShouldBeNull();
        var agent = await verify.Agents.SingleAsync(a => a.Id == scenario.AgentId);
        agent.PersistentSessionId.ShouldBe(scenario.SessionId.ToString("D"));
        var incident = await verify.AgentIncidents.SingleAsync(
            i => i.SessionId == scenario.SessionId && i.Kind == AgentIncidentKind.LivenessProbeFailed);
        incident.FailureReason.ShouldNotBeNull();
        incident.FailureReason.ShouldStartWith("standingBoot:v1;");
        incident.AgentId.ShouldBe(scenario.AgentId);
        incident.Message.ShouldContain("Detection only");
    }

    [Test]
    public async Task boot_silence_preserves_existing_failure_history_without_creating_a_latch()
    {
        // CARD-1156 reversal of the_third_consecutive_failure_latches_the_mechanism_off_instead_of_restarting.
        // With the stop retired there is no restart ladder for this sweep to drive and nothing to
        // latch off: existing failure history is preserved untouched and no latch is created. The
        // Error severity stays, for the new reason: the 30-minute silence is past the operator due.
        await using var scenario = new Scenario();
        await scenario.SeedAgentAsync(alwaysOn: true, consecutiveFailures: 2);
        await scenario.SeedPromptAsync(minutesAgo: 30);
        await scenario.ArmAsync();

        await scenario.SweepAsync();

        await using var verify = CreateContext();
        var state = await verify.AgentSupervisionStates.SingleAsync(s => s.AgentId == scenario.AgentId);
        state.LivenessLatchedAt.ShouldBeNull("boot silence creates no latch");
        state.ConsecutiveFailures.ShouldBe(2, "existing failure history is preserved, not incremented");
        state.NextRestartAt.ShouldBeNull();
        var incident = await verify.AgentIncidents.SingleAsync(
            i => i.SessionId == scenario.SessionId && i.Kind == AgentIncidentKind.LivenessProbeFailed);
        incident.Severity.ShouldBe(AlertSeverity.Error);
        incident.Message.ShouldNotContain("stopped restarting");
        incident.Message.ShouldContain("Detection only");
        scenario.Stopper.Killed.ShouldBeEmpty("boot silence never stops the session");
    }

    // ---- negative controls -----------------------------------------------------------------------

    [Test]
    public async Task a_slow_but_alive_boot_that_answers_before_the_deadline_is_never_touched()
    {
        // N2. The failure mode of a too-short deadline is killing healthy sessions, which is
        // exactly why the number is measured rather than chosen.
        await using var scenario = new Scenario();
        await scenario.SeedAgentAsync(alwaysOn: true);
        await scenario.SeedPromptAsync(minutesAgo: Deadline - 1);
        await scenario.ArmAsync();

        (await scenario.SweepAsync()).ShouldBe(0);

        await using var verify = CreateContext();
        (await verify.AgentIncidents.AnyAsync(i => i.SessionId == scenario.SessionId)).ShouldBeFalse();
        (await verify.AgentSessions.SingleAsync(s => s.Id == scenario.SessionId))
            .BootReplyDueAt.ShouldNotBeNull("still waiting, still armed");
    }

    [Test]
    public async Task an_answered_boot_turn_disarms_cleanly_and_raises_nothing()
    {
        await using var scenario = new Scenario();
        await scenario.SeedAgentAsync(alwaysOn: true);
        await scenario.SeedPromptAsync(minutesAgo: 30);
        await scenario.ArmAsync();
        await scenario.SeedRowAsync(TranscriptKinds.AssistantText, minutesAgo: 1);

        (await scenario.SweepAsync()).ShouldBe(0);

        await using var verify = CreateContext();
        (await verify.AgentIncidents.AnyAsync(i => i.SessionId == scenario.SessionId)).ShouldBeFalse();
        var session = await verify.AgentSessions.SingleAsync(s => s.Id == scenario.SessionId);
        session.BootPromptSequence.ShouldBeNull();
        session.BootReplyDueAt.ShouldBeNull();
    }

    [Test]
    public async Task a_session_with_no_transcript_ground_truth_is_neither_armed_nor_judged()
    {
        // N3. OpenCode/Raw deliver blind, so there is nothing to judge silence against and a
        // screen-only verdict one rung up is what CARD-0055/CARD-0264 forbid.
        await using var scenario = new Scenario(AgentKind.OpenCode);
        await scenario.SeedAgentAsync(alwaysOn: true);
        await scenario.SeedPromptAsync(minutesAgo: 30);

        (await scenario.SweepAsync()).ShouldBe(0);

        await using var verify = CreateContext();
        (await verify.AgentIncidents.AnyAsync(i => i.SessionId == scenario.SessionId)).ShouldBeFalse();
    }

    [Test]
    public async Task a_session_that_has_already_answered_on_this_launch_is_never_armed_at_all()
    {
        // N4 at the SESSION scope. A warm delegate session that answered its previous task is not
        // on a boot turn, so the session-scoped watch declines it entirely and the task-scoped arm
        // (which measures from DispatchedAt, not StartedAt) is the one that judges the new brief.
        // The sequence bound that makes THAT safe is pinned in BootReplyWatchTests — this asserts
        // the sweep never invents a watch for a session whose launch has visibly produced work.
        await using var scenario = new Scenario();
        await scenario.SeedAgentAsync(alwaysOn: true);
        await scenario.SeedRowAsync(TranscriptKinds.AssistantText, minutesAgo: 200);
        await scenario.SeedRowAsync(TranscriptKinds.TurnEnd, minutesAgo: 199);
        await scenario.SeedPromptAsync(minutesAgo: 30);

        (await scenario.SweepAsync()).ShouldBe(0);

        await using var verify = CreateContext();
        (await verify.AgentSessions.SingleAsync(s => s.Id == scenario.SessionId))
            .BootReplyDueAt.ShouldBeNull();
    }

    [Test]
    public async Task a_redraw_with_no_model_row_is_still_overdue()
    {
        // N7. The CARD-0055 rule, restated one rung up: screen movement is wedge evidence, not
        // reply evidence. The only rows here are queue housekeeping and a title.
        await using var scenario = new Scenario();
        await scenario.SeedAgentAsync(alwaysOn: true);
        await scenario.SeedPromptAsync(minutesAgo: 30);
        await scenario.ArmAsync();
        await scenario.SeedRowAsync(TranscriptKinds.QueueEnqueue, minutesAgo: 20);
        await scenario.SeedRowAsync(TranscriptKinds.TurnTitle, minutesAgo: 19);

        (await scenario.SweepAsync()).ShouldBe(1);
    }

    [Test]
    public async Task a_session_owned_by_an_open_delegate_task_is_left_to_the_deadline_sweep()
    {
        // ONE OWNER PER POPULATION. The dispatcher's overdue sweep detects and warns on an open
        // delegate's boot stall (CARD-1151: no failure, stop or retry); raising here as well would
        // be a second row for the same silence.
        await using var scenario = new Scenario();
        await scenario.SeedAgentAsync(alwaysOn: false);
        await scenario.SeedPromptAsync(minutesAgo: 30);
        await scenario.ArmAsync();
        await scenario.SeedOpenTaskAsync();

        (await scenario.SweepAsync()).ShouldBe(0);

        await using var verify = CreateContext();
        (await verify.AgentIncidents.AnyAsync(i => i.SessionId == scenario.SessionId)).ShouldBeFalse();
    }

    /// <summary>
    /// CARD-1184. The generic <c>bootSeq=</c> headline may say the boot prompt was confirmed only
    /// when the watched row is a transcript <c>UserPrompt</c>. A queued prompt record is named as
    /// queued and carries no delivery verdict.
    /// </summary>
    [Test]
    public async Task C1184_Generic_diagnostic_confirms_a_boot_prompt_only_with_a_user_prompt()
    {
        await using (var queued = new Scenario())
        {
            await queued.SeedAgentAsync(alwaysOn: false);
            await queued.SeedRowAsync(TranscriptKinds.QueuedUserPrompt, minutesAgo: 30, "still queued");
            await queued.ArmAsync();

            long sequence;
            await using (var armed = CreateContext())
            {
                var session = await armed.AgentSessions.SingleAsync(s => s.Id == queued.SessionId);
                session.BootPromptSequence.ShouldNotBeNull();
                sequence = session.BootPromptSequence!.Value;
                (await armed.TranscriptEntries.CountAsync(
                    t => t.AgentSessionId == queued.SessionId && t.Kind == TranscriptKinds.UserPrompt))
                    .ShouldBe(0, "control: a queued record is not a UserPrompt");
            }

            (await queued.SweepAsync()).ShouldBe(1);

            await using var verify = CreateContext();
            var incident = await verify.AgentIncidents.SingleAsync(
                i => i.SessionId == queued.SessionId && i.Kind == AgentIncidentKind.LivenessProbeFailed);
            incident.FailureReason.ShouldBe(BootReplyWatchdogService.EpisodeKey(sequence));
            incident.Message.ShouldStartWith(
                $"Boot queued prompt record at sequence {sequence}; no assistant, thinking, tool or turn-end row in ");
            incident.Message.ShouldNotContain("confirmed", Case.Insensitive);
            incident.Message.ShouldNotContain("accepted", Case.Insensitive);
            incident.Message.ShouldNotContain("delivered", Case.Insensitive);
            (await verify.AgentSessions.SingleAsync(s => s.Id == queued.SessionId))
                .BootPromptSequence.ShouldBeNull("the generic diagnostic disarms");
        }

        await using (var accepted = new Scenario())
        {
            await accepted.SeedAgentAsync(alwaysOn: false);
            await accepted.SeedPromptAsync(minutesAgo: 30);
            await accepted.ArmAsync();

            long sequence;
            await using (var armed = CreateContext())
            {
                var session = await armed.AgentSessions.SingleAsync(s => s.Id == accepted.SessionId);
                session.BootPromptSequence.ShouldNotBeNull();
                sequence = session.BootPromptSequence!.Value;
                var row = await armed.TranscriptEntries.SingleAsync(
                    t => t.AgentSessionId == accepted.SessionId && t.Sequence == sequence);
                row.Kind.ShouldBe(TranscriptKinds.UserPrompt, "control: the watched row is a UserPrompt");
            }

            (await accepted.SweepAsync()).ShouldBe(1);

            await using var verify = CreateContext();
            var incident = await verify.AgentIncidents.SingleAsync(
                i => i.SessionId == accepted.SessionId && i.Kind == AgentIncidentKind.LivenessProbeFailed);
            incident.FailureReason.ShouldBe(BootReplyWatchdogService.EpisodeKey(sequence));
            incident.Message.ShouldStartWith(
                $"Boot prompt confirmed at sequence {sequence}; no assistant, thinking, tool or turn-end row in ");
        }
    }

    [Test]
    public async Task a_zero_deadline_disables_the_sweep_entirely()
    {
        await using var scenario = new Scenario();
        await scenario.SeedAgentAsync(alwaysOn: true);
        await scenario.SeedPromptAsync(minutesAgo: 30);
        await scenario.ArmAsync();

        (await scenario.SweepAsync(deadlineMinutes: 0)).ShouldBe(0);
    }

    [Test]
    public async Task an_unarmed_live_session_is_re_derived_rather_than_left_unwatched()
    {
        // P5's other half: a watch a restart lost (or a launch path that typed outside the
        // message queue) is re-derived from the same predicate on the same prompt-anchored clock.
        await using var scenario = new Scenario();
        await scenario.SeedAgentAsync(alwaysOn: true);
        await scenario.SeedPromptAsync(minutesAgo: 30);
        // Deliberately NOT armed.

        (await scenario.SweepAsync()).ShouldBe(1);
    }

    /// <summary>CARD-2870: a watch that could not be saved belongs to the next tick. Written with the next session it would
    /// replace the watch that a delivery armed meanwhile, and the newer prompt would go unwatched.</summary>
    [Test]
    public async Task A_watch_that_could_not_be_saved_is_not_written_with_the_next_session()
    {
        await using var one = new Scenario();
        await using var two = new Scenario();
        Guid[] mine = [one.SessionId, two.SessionId];
        await one.SeedPromptAsync(minutesAgo: 1);
        await two.SeedPromptAsync(minutesAgo: 1);

        Guid? failed = null;
        var fault = new ThrowOnceSaveInterceptor(when: context =>
        {
            var changed = context.ChangeTracker.Entries<AgentSession>()
                .Where(e => e.State == EntityState.Modified && mine.Contains(e.Entity.Id)).Select(e => e.Entity.Id).ToList();
            if (failed is not null || changed.Count == 0)
                return false;
            failed = changed.Single();
            using var delivery = CreateContext();
            delivery.AgentSessions.Where(s => s.Id == failed)
                .ExecuteUpdate(set => set.SetProperty(s => s.BootPromptSequence, 99L));
            return true;
        });
        await one.SweepAsync(interceptor: fault);

        await using var verify = CreateContext();
        var watches = await verify.AgentSessions.Where(s => mine.Contains(s.Id))
            .ToDictionaryAsync(s => s.Id, s => s.BootPromptSequence);
        watches[failed.ShouldNotBeNull()].ShouldBe(99, "the newer watch stays");
        watches[mine.Single(id => id != failed)].ShouldBe(1, "the next session is still armed");
    }

    private sealed class WatchNeverSaves(Guid bad) : SaveChangesInterceptor
    {
        public int Hits { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<AgentSession>()
                .Any(e => e.State == EntityState.Modified && e.Entity.Id == bad))
            {
                Hits++;
                throw new InvalidOperationException("this watch never saves");
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    /// <summary>CARD-2870: wherever it stands in the list, a session whose watch never saves costs only its own watch.</summary>
    [Test]
    public async Task A_watch_that_never_saves_does_not_cost_the_other_sessions_theirs()
    {
        await using var a = new Scenario();
        await using var b = new Scenario();
        await using var c = new Scenario();
        Guid[] all = [a.SessionId, b.SessionId, c.SessionId];
        foreach (var scenario in new[] { a, b, c })
            await scenario.SeedPromptAsync(minutesAgo: 1);

        foreach (var bad in all)
        {
            await using (var reset = CreateContext())
                await reset.AgentSessions.Where(s => all.Contains(s.Id)).ExecuteUpdateAsync(set => set
                    .SetProperty(s => s.BootPromptSequence, (long?)null).SetProperty(s => s.BootReplyDueAt, (DateTime?)null));
            var fault = new WatchNeverSaves(bad);
            for (var tick = 0; tick < 3; tick++)
                await a.SweepAsync(interceptor: fault);

            fault.Hits.ShouldBe(3, "one try per tick");
            await using var verify = CreateContext();
            (await verify.AgentSessions.Where(s => all.Contains(s.Id) && s.BootPromptSequence == null).Select(s => s.Id).ToListAsync())
                .ShouldBe([bad]);
        }
    }

    [Test]
    public async Task C1403_sweep_checks_unarmed_sessions_in_one_command()
    {
        // CARD-1403 S1 / V-3: five live sessions that answered on this launch and so keep null
        // watch columns forever. The self-heal used to ask each of them its own reply EXISTS on
        // every tick; the sweep now asks all of them in one command.
        var scenarios = Enumerable.Range(0, 5).Select(_ => new Scenario()).ToArray();
        try
        {
            foreach (var scenario in scenarios)
            {
                await scenario.SeedPromptAsync(minutesAgo: 30);
                await scenario.SeedRowAsync(TranscriptKinds.AssistantText, minutesAgo: 29);
            }

            var budget = new QueryBudget(null, BootReplyStore.ReplyExistsTag);
            using (var scope = budget.Begin())
            {
                await scenarios[0].SweepAsync(interceptor: budget);
                scope.ShouldBeWithin(1);
                scope.Count.ShouldBe(1);
            }

            // D-3: the same sweep with 100 ms injected per reply command. The count is the
            // assertion; the elapsed time is evidence for the test output only.
            budget.Delay = TimeSpan.FromMilliseconds(100);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            using (var scope = budget.Begin())
            {
                await scenarios[0].SweepAsync(interceptor: budget);
                Console.WriteLine($"C1403 boot sweep with 100 ms per reply command: {scope.Count} command(s), "
                    + $"{clock.ElapsedMilliseconds} ms elapsed");
                scope.Count.ShouldBe(1);
            }

            await using var verify = CreateContext();
            var ids = scenarios.Select(s => s.SessionId).ToArray();
            (await verify.AgentSessions.Where(s => ids.Contains(s.Id)).ToListAsync())
                .ShouldAllBe(s => s.BootPromptSequence == null && s.BootReplyDueAt == null);
        }
        finally
        {
            foreach (var scenario in scenarios) await scenario.DisposeAsync();
        }
    }

    [Test]
    public async Task C1403_batch_reply_check_matches_single_session_check()
    {
        // CARD-1403 S1 / V-4: one predicate source. Each case is one session; the batch over all of
        // them must give every session the answer the single-session form gives, and both must
        // give the answer the predicate defines.
        var afterClock = new Scenario();
        var beforeClock = new Scenario();
        var rulesTurn = new Scenario();
        var turnEndOnly = new Scenario();
        var promptOnly = new Scenario();
        var all = new[] { afterClock, beforeClock, rulesTurn, turnEndOnly, promptOnly };
        try
        {
            await afterClock.SeedRowAsync(TranscriptKinds.AssistantText, minutesAgo: 10);
            await beforeClock.SeedRowAsync(TranscriptKinds.AssistantText, minutesAgo: 60);
            await rulesTurn.SeedRowAsync(TranscriptKinds.UserPrompt, minutesAgo: 12, "[antiphon-grok-rules:c1403]");
            await rulesTurn.SeedRowAsync(TranscriptKinds.AssistantText, minutesAgo: 11);
            await rulesTurn.SeedRowAsync(TranscriptKinds.TurnEnd, minutesAgo: 10);
            await rulesTurn.SeedRulesTurnAsync(promptSequence: 1, turnEndSequence: 3);
            await turnEndOnly.SeedRowAsync(TranscriptKinds.TurnEnd, minutesAgo: 10);
            await promptOnly.SeedPromptAsync(minutesAgo: 10);

            var clock = DateTime.UtcNow.AddMinutes(-30);
            await using var db = CreateContext();
            var batch = await BootReplyWatch.HasModelReplySinceBatchAsync(
                new BootReplyStore(db), all.Select(s => (s.SessionId, clock)).ToArray(), CancellationToken.None);
            batch.OrderBy(id => id).ToArray()
                .ShouldBe(new[] { afterClock.SessionId, turnEndOnly.SessionId }.OrderBy(id => id).ToArray());
            foreach (var scenario in all)
            {
                (await BootReplyWatch.HasModelReplySinceAsync(new BootReplyStore(db), scenario.SessionId, clock, CancellationToken.None))
                    .ShouldBe(batch.Contains(scenario.SessionId), $"session {Array.IndexOf(all, scenario)}");
            }
        }
        finally
        {
            foreach (var scenario in all) await scenario.DisposeAsync();
        }
    }

    // ---- helpers ---------------------------------------------------------------------------------

    private static AppDbContext CreateContext() => new(TestDbFixture.CreateDbContextOptions());

    private sealed class Scenario : IAsyncDisposable
    {
        private readonly AgentKind _kind;
        private long _seq;

        public Scenario(AgentKind kind = AgentKind.ClaudeCode)
        {
            _kind = kind;
            SessionId = Guid.NewGuid();
        }

        public Guid SessionId { get; }
        public Guid AgentId { get; private set; }
        public RecordingSessionStopper Stopper { get; } = new();

        public async Task SeedAgentAsync(bool alwaysOn, int consecutiveFailures = 0)
        {
            AgentId = Guid.NewGuid();
            var name = $"bw-{AgentId:N}"[..16];
            var now = DateTime.UtcNow;
            await using var db = CreateContext();
            db.Agents.Add(new Agent
            {
                Id = AgentId,
                Name = name,
                Slug = name,
                WorkingDirectory = Path.GetTempPath(),
                Details = "CARD-0312 boot-reply watchdog test agent.",
                Status = AgentStatus.Running,
                ModelLevel = AgentModelLevel.Frontier,
                AlwaysOn = alwaysOn,
                PersistentSessionId = SessionId.ToString("D"),
                CreatedAt = now,
                UpdatedAt = now,
            });
            if (consecutiveFailures > 0)
            {
                db.AgentSupervisionStates.Add(new AgentSupervisionState
                {
                    AgentId = AgentId,
                    ConsecutiveFailures = consecutiveFailures,
                    UpdatedAt = now,
                });
            }

            await EnsureSessionAsync(db);
            await db.SaveChangesAsync();
        }

        public Task SeedPromptAsync(int minutesAgo) =>
            SeedRowAsync(TranscriptKinds.UserPrompt, minutesAgo, "the brief");

        public async Task SeedRowAsync(string kind, int minutesAgo, string? text = null)
        {
            await using var db = CreateContext();
            await EnsureSessionAsync(db);
            var at = DateTime.UtcNow.AddMinutes(-minutesAgo);
            db.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(),
                AgentSessionId = SessionId,
                Sequence = ++_seq,
                Kind = kind,
                Uuid = $"bwd-{Guid.NewGuid():N}",
                Role = kind == TranscriptKinds.UserPrompt ? "user" : "assistant",
                Text = text,
                Timestamp = at,
                CreatedAt = at,
                StopReason = kind == TranscriptKinds.TurnEnd ? "end_turn" : null,
            });
            await db.SaveChangesAsync();
        }

        public async Task SeedRulesTurnAsync(long promptSequence, long? turnEndSequence)
        {
            await using var db = CreateContext();
            await EnsureSessionAsync(db);
            db.SessionQueuedMessages.Add(new SessionQueuedMessage
            {
                Id = Guid.NewGuid(),
                AgentSessionId = SessionId,
                Sequence = 1,
                Body = "[antiphon-grok-rules:c1403]",
                CreatedAt = DateTime.UtcNow,
                RulesRefreshKey = "c1403:" + Guid.NewGuid().ToString("N"),
                RulesPromptSequence = promptSequence,
                RulesTurnEndSequence = turnEndSequence,
                Status = QueuedMessageStatus.Sent,
            });
            await db.SaveChangesAsync();
        }

        public async Task ArmAsync()
        {
            await using var db = CreateContext();
            await BootReplyWatch.TryArmAsync(new BootReplyStore(db), SessionId, Deadline, CancellationToken.None);
            await db.SaveChangesAsync();
        }

        public async Task SeedOpenTaskAsync()
        {
            var id = Guid.NewGuid();
            var now = DateTime.UtcNow.AddMinutes(-60);
            await using var db = CreateContext();
            db.AgentTasks.Add(new AgentTask
            {
                Id = id,
                RootTaskId = id,
                Title = "boot-reply watchdog stand-down",
                Goal = "owned by the deadline sweep",
                Role = AgentTaskRole.Code,
                ModelLevel = AgentModelLevel.Frontier,
                Workspace = WorkspaceMode.Shared,
                WorkingDirectory = Path.GetTempPath(),
                AgentSessionId = SessionId,
                Status = AgentTaskStatus.Dispatched,
                CreatedAt = now,
                DispatchedAt = now,
            });
            await db.SaveChangesAsync();
            TaskId = id;
        }

        public Guid? TaskId { get; private set; }

        public async Task<int> SweepAsync(int deadlineMinutes = Deadline, IInterceptor? interceptor = null)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<AppDbContext>(o =>
            {
                o.UseNpgsql(TestDbFixture.ConnectionString);
                if (interceptor is not null) o.AddInterceptors(interceptor);
            });
            services.AddSingleton<IDelegateSessionStopper>(Stopper);
            services.AddScoped<IBootReplyWatchdogStore, BootReplyWatchdogStore>();
            services.AddScoped<IUnitOfWork, EfUnitOfWork>();
            var provider = services.BuildServiceProvider();
            var sweep = new BootReplyWatchdogService(
                provider.GetRequiredService<IServiceScopeFactory>(),
                Options.Create(new DelegationSettings
                {
                    BootModelWaitDeadlineMinutes = deadlineMinutes,
                }),
                TimeProvider.System,
                NullLogger<BootReplyWatchdogService>.Instance);
            // The sweep is fleet-global against the shared test Postgres, so its own return value
            // also counts whatever else is live right now. Every assertion here is about THIS
            // scenario's session, so the number returned is the delta on that session alone.
            var before = await CountMineAsync();
            await sweep.SweepAsync(CancellationToken.None);
            await provider.DisposeAsync();
            return await CountMineAsync() - before;
        }

        private async Task<int> CountMineAsync()
        {
            await using var db = CreateContext();
            return await db.AgentIncidents.CountAsync(
                i => i.SessionId == SessionId && i.Kind == AgentIncidentKind.LivenessProbeFailed);
        }

        private async Task EnsureSessionAsync(AppDbContext db)
        {
            if (await db.AgentSessions.AnyAsync(s => s.Id == SessionId))
                return;
            var started = DateTime.UtcNow.AddHours(-6);
            db.AgentSessions.Add(new AgentSession
            {
                Id = SessionId,
                DefinitionName = "bootwatchdog-test",
                AgentKind = _kind,
                Status = SessionStatus.Running,
                Cwd = Path.GetTempPath(),
                Cols = 120,
                Rows = 30,
                CreatedAt = started,
                StartedAt = started,
                LastSeenAt = DateTime.UtcNow,
            });
        }

        public async ValueTask DisposeAsync()
        {
            await using var db = CreateContext();
            await db.AgentIncidents.Where(i => i.SessionId == SessionId).ExecuteDeleteAsync();
            if (AgentId != Guid.Empty)
                await db.AgentIncidents.Where(i => i.AgentId == AgentId).ExecuteDeleteAsync();
            await db.SessionQueuedMessages.Where(m => m.AgentSessionId == SessionId).ExecuteDeleteAsync();
            await db.TranscriptEntries.Where(e => e.AgentSessionId == SessionId).ExecuteDeleteAsync();
            if (TaskId is Guid taskId)
                await db.AgentTasks.Where(t => t.Id == taskId).ExecuteDeleteAsync();
            await db.AgentSessions.Where(s => s.Id == SessionId).ExecuteDeleteAsync();
            if (AgentId != Guid.Empty)
            {
                await db.AgentSupervisionStates.Where(s => s.AgentId == AgentId).ExecuteDeleteAsync();
                await db.Agents.Where(a => a.Id == AgentId).ExecuteDeleteAsync();
            }
        }
    }
}
