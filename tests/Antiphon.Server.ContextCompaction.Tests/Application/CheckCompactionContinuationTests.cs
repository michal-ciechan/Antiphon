using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public class CheckCompactionContinuationTests
{
    [Test]
    public async Task Successful_unchanged_pull_confirms_but_failed_pull_does_not()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var world = await SeedAsync(schema.ConnectionString);
        await using var db = NewDb(schema.ConnectionString);
        var runner = Runner(world, success: false);
        var service = Service(db, world.Now, runner, new RecordingResume(world.SessionId, world.Generation2));
        await service.SweepAsync(CancellationToken.None);

        (await db.CheckCompactionRecoveries.CountAsync()).ShouldBe(0);
        runner.CompactionStops.Count.ShouldBe(0);

        await using var confirmed = NewDb(schema.ConnectionString);
        var live = Runner(world, success: true);
        await Service(confirmed, world.Now, live, new RecordingResume(world.SessionId, world.Generation2))
            .SweepAsync(CancellationToken.None);
        var episode = await confirmed.CheckCompactionRecoveries.SingleAsync();
        episode.State.ShouldBe(CheckCompactionRecoveryState.ResumeReserved);
        episode.AttemptId.ShouldNotBeNull();
        live.CompactionStops.Count.ShouldBe(1);
        live.KillCalls.ShouldBe(0);
        (await confirmed.AgentSessions.SingleAsync()).TerminationSource
            .ShouldBe(SessionTerminationSource.CompactionContinuationRecovery);
    }

    [Test]
    public async Task Confirmed_episode_survives_restart_and_incident_pruning()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var world = await SeedAsync(schema.ConnectionString);
        await using var first = NewDb(schema.ConnectionString);
        await Service(first, world.Now, Runner(world, success: true), new RecordingResume(world.SessionId, world.Generation2))
            .SweepAsync(CancellationToken.None);
        var episodeId = (await first.CheckCompactionRecoveries.SingleAsync()).Id;

        await using var prune = NewDb(schema.ConnectionString);
        await prune.AgentIncidents.ExecuteDeleteAsync();
        var kept = await prune.CheckCompactionRecoveries.SingleAsync();
        kept.Id.ShouldBe(episodeId);
        kept.State.ShouldBe(CheckCompactionRecoveryState.ResumeReserved);
    }

    /// <summary>CARD-2786. Busy proves nothing about the turn, so it is neither a stop nor a failed one.</summary>
    [Test]
    public async Task C2786_A_stop_that_found_the_session_busy_is_asked_again_with_the_same_attempt()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var world = await SeedAsync(schema.ConnectionString);
        var runner = Runner(world, success: true);
        var stops = runner.CompactionStopResultFor;
        runner.CompactionStopResultFor = Busy(world);

        var waiting = await SweepAsync(schema.ConnectionString, world, runner, world.Now);
        waiting.State.ShouldBe(CheckCompactionRecoveryState.StopRequested);
        waiting = await SweepAsync(schema.ConnectionString, world, runner, world.Now.AddMinutes(9));
        waiting.State.ShouldBe(CheckCompactionRecoveryState.StopRequested);
        runner.CompactionStopResultFor = stops;
        var stopped = await SweepAsync(schema.ConnectionString, world, runner, world.Now.AddMinutes(9.5));

        stopped.State.ShouldBe(CheckCompactionRecoveryState.ResumeReserved);
        runner.CompactionStops.Count.ShouldBe(3);
        runner.CompactionStops.ShouldAllBe(request => request.AttemptId == stopped.AttemptId);
        runner.KillCalls.ShouldBe(0);
    }

    [Test]
    public async Task C2786_A_session_that_stays_busy_needs_a_decision_and_is_not_stopped()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var world = await SeedAsync(schema.ConnectionString);
        var runner = Runner(world, success: true);
        runner.CompactionStopResultFor = Busy(world);
        (await SweepAsync(schema.ConnectionString, world, runner, world.Now)).State.ShouldBe(CheckCompactionRecoveryState.StopRequested);

        var episode = await SweepAsync(schema.ConnectionString, world, runner, world.Now.AddMinutes(10));

        episode.State.ShouldBe(CheckCompactionRecoveryState.NeedsDecision);
        episode.Reason.ShouldBe(CompactionStopOutcomes.Busy);
        runner.KillCalls.ShouldBe(0);
        await using var db = NewDb(schema.ConnectionString);
        (await db.AgentSessions.SingleAsync()).Status.ShouldBe(SessionStatus.Running);
    }

    /// <summary>The stop request of one seat that could not be saved must not be written with the next seat's: a later
    /// pass would then stop the session without looking at its transcript again, and its allowance would be spent.</summary>
    [Test]
    public async Task A_stop_request_that_was_not_saved_is_not_written_with_the_next_seat()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var one = await SeedAsync(schema.ConnectionString);
        await SeedAsync(schema.ConnectionString);
        var runner = Runner(one, success: true);
        runner.GetOverride = (id, _) => Task.FromResult(new SessionRunnerSessionDto(
            id, 1, one.Accepted, "Running", null, AgentExitReason.Unknown, 4, AcceptedStartedAt: one.Accepted));
        runner.CompactionStopResultFor = Busy(one);
        var fault = new ThrowOnceSaveInterceptor(when: context => context.ChangeTracker.Entries<CheckCompactionRecovery>()
            .Any(e => e.State == EntityState.Modified && e.Entity.State == CheckCompactionRecoveryState.StopRequested));
        await using (var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>(
            TestDbFixture.CreateDbContextOptions(schema.ConnectionString)).AddInterceptors(fault).Options))
            await Service(db, one.Now, runner, new RecordingResume(one.SessionId, one.Generation2)).SweepAsync(CancellationToken.None);

        var asked = runner.CompactionStops.ShouldHaveSingleItem();
        await using var read = NewDb(schema.ConnectionString);
        var episodes = await read.CheckCompactionRecoveries.ToListAsync();
        episodes.Count.ShouldBe(2);
        episodes.Single(e => e.AttemptId == asked.AttemptId).State.ShouldBe(CheckCompactionRecoveryState.StopRequested);
        var unsaved = episodes.Single(e => e.AttemptId != asked.AttemptId);
        unsaved.State.ShouldBe(CheckCompactionRecoveryState.Confirmed, "its stop request was not saved");
        (await read.AgentSupervisionStates.SingleAsync(s => s.AgentId == unsaved.PhysicalAgentId))
            .LastAutomaticCompactionRestartAt.ShouldBeNull();
    }

    // Each on a fresh context, as every pass of the server has its own.
    private static async Task<CheckCompactionRecovery> SweepAsync(
        string connectionString, World world, FakeSessionRunnerClient runner, DateTime now)
    {
        await using var db = NewDb(connectionString);
        await Service(db, now, runner, new RecordingResume(world.SessionId, world.Generation2)).SweepAsync(CancellationToken.None);
        await using var read = NewDb(connectionString);
        return await read.CheckCompactionRecoveries.SingleAsync();
    }

    private static Func<CompactionContinuationStopRequest, CompactionContinuationStopResult> Busy(World world) =>
        request => new(world.SessionId, request.AttemptId, false, CompactionStopOutcomes.Busy);

    private static FakeSessionRunnerClient Runner(World world, bool success) => new()
    {
        AdvertiseCompactionStop = true,
        GetOverride = (_, _) => Task.FromResult(new SessionRunnerSessionDto(
            world.SessionId, 1, world.Accepted, "Running", null, AgentExitReason.Unknown, 4,
            AcceptedStartedAt: world.Accepted)),
        CompactionObservation = success
            ? new CompactionTailObservation(
                CompactionObservationStatuses.Success, true, 80, "bind-1", 3, 4, "boundary-1", "cont-1")
            : CompactionTailObservation.Unavailable(),
        CompactionStopResultFor = request => new CompactionContinuationStopResult(
            world.SessionId, request.AttemptId, true, CompactionStopOutcomes.Exited, world.Accepted),
    };

    private static CheckCompactionContinuationService Service(
        AppDbContext db, DateTime now, FakeSessionRunnerClient runner, RecordingResume resume) =>
        new(new Antiphon.Server.Infrastructure.Data.CheckCompactionContinuationStore(db), new Antiphon.Server.Infrastructure.Data.EfUnitOfWork(db), new FixedClock(now), Options.Create(new DelegationSettings()),
            new CheckCompactionContinuationGate(),
            NullLogger<CheckCompactionContinuationService>.Instance,
            runner, resume);

    private static AppDbContext NewDb(string connectionString) =>
        new(TestDbFixture.CreateDbContextOptions(connectionString));

    private static async Task<World> SeedAsync(string connectionString)
    {
        var accepted = SessionGeneration.Normalize(new DateTime(2026, 9, 14, 22, 50, 7, DateTimeKind.Utc));
        var promptAt = accepted.AddMinutes(1);
        var boundaryAt = promptAt.AddSeconds(3);
        var continuationAt = promptAt.AddSeconds(4);
        var now = continuationAt.AddMinutes(10);
        var sessionId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var checkId = Guid.NewGuid();
        await using var db = NewDb(connectionString);
        db.Agents.Add(new Agent
        {
            Id = agentId,
            Name = "check",
            Slug = "check-" + agentId.ToString("N")[..8],
            WorkingDirectory = Path.GetTempPath(),
            Kind = AgentKind.ClaudeCode,
            AlwaysOn = true,
            Status = AgentStatus.Running,
            StandingSpecialistRole = AgentTaskRole.Check,
            StandingSpecialistOwnerId = agentId,
            PersistentSessionId = sessionId.ToString("D"),
            CreatedAt = accepted,
            UpdatedAt = accepted,
        });
        db.AgentSessions.Add(new AgentSession
        {
            Id = sessionId,
            StandingAgentId = agentId,
            DefinitionName = "claude",
            AgentKind = AgentKind.ClaudeCode,
            Status = SessionStatus.Running,
            Cwd = Path.GetTempPath(),
            CreatedAt = accepted,
            StartedAt = accepted,
            LastSeenAt = now,
        });
        db.AgentTasks.Add(new AgentTask
        {
            Id = checkId,
            RootTaskId = checkId,
            Title = "check",
            Goal = "look",
            Role = AgentTaskRole.Check,
            Kind = AgentTaskKind.Worker,
            Status = AgentTaskStatus.Succeeded,
            AgentId = agentId,
            AgentSessionId = sessionId,
            WorkingDirectory = Path.GetTempPath(),
            CreatedAt = promptAt,
            CompletedAt = promptAt,
        });
        db.TranscriptEntries.AddRange(
            Entry(sessionId, 10, TranscriptKinds.TurnEnd, null, accepted),
            Entry(sessionId, 11, TranscriptKinds.UserPrompt, "check " + checkId.ToString("D"), promptAt),
            Entry(sessionId, 12, TranscriptKinds.CompactBoundary, "Context compacted (auto)", boundaryAt, "boundary-1"),
            Entry(sessionId, 13, TranscriptKinds.UserPrompt,
                TranscriptKinds.CompactionContinuationPromptPrefix + " summary", continuationAt, "cont-1"));
        await db.SaveChangesAsync();
        return new World(sessionId, accepted, SessionGeneration.Next(accepted, now), now);
    }

    private static TranscriptEntry Entry(
        Guid sessionId, long sequence, string kind, string? text, DateTime at, string? uuid = null) => new()
    {
        Id = Guid.NewGuid(),
        AgentSessionId = sessionId,
        Sequence = sequence,
        Kind = kind,
        Text = text,
        Timestamp = at,
        CreatedAt = at,
        Uuid = uuid,
    };

    private sealed record World(Guid SessionId, DateTime Accepted, DateTime Generation2, DateTime Now);

    private sealed class RecordingResume(Guid sessionId, DateTime generation) : ICompactionContinuationResume
    {
        public Task<CompactionResumeResult> ResumeAsync(Guid episodeId, CancellationToken ct) =>
            Task.FromResult(new CompactionResumeResult(true, sessionId, generation, "reserved"));
    }

    private sealed class FixedClock(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now, TimeSpan.Zero);
    }
}
