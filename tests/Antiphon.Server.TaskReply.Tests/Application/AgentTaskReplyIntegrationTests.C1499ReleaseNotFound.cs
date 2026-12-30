using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-1499: a phone-home <c>ReleaseSlot</c> evicts the runner's record once the process is gone,
/// so the read that follows a release the runner answered as exited is a 404 "Session '...' was not
/// found". Settlement used to record that as an undelivered kill and raise a false
/// <see cref="AgentIncidentKind.DelegateReleaseUnresolved"/> Error. The guards keep the Error for a
/// kill that failed, a read that timed out, a release that did not report an exit and a runner
/// that still lists the session live.
/// </summary>
public partial class AgentTaskReplyIntegrationTests
{
    [Test]
    [Arguments("killed")]
    [Arguments("already-released")]
    public async Task C1499_a_release_the_runner_answers_exited_then_not_found_is_a_normal_release(string answer)
    {
        var runner = new ReleaseEvictingRunner
        {
            KillAnswer = (id, generation) => answer == "killed"
                ? new(id, true, KillGenerationOutcomes.Killed, generation)
                : new(id, false, KillGenerationOutcomes.AlreadyExited, generation),
        };

        await using var h = await CreateReleaseEvictingHarnessAsync(runner);
        var (agentId, sessionId) = await SettleThroughReleaseEvictingRunnerAsync(h, runner);

        runner.Reads.ShouldBe([sessionId]);
        await using var verify = CreateContext();
        (await verify.Agents.AnyAsync(a => a.Id == agentId)).ShouldBeFalse("a confirmed release retires the pool row");
        var session = await verify.AgentSessions.SingleAsync(s => s.Id == sessionId);
        session.Status.ShouldBe(SessionStatus.Stopped);
        session.FailureReason.ShouldBeNull("the kill was delivered and confirmed");
        (await verify.AgentIncidents.CountAsync(i => i.SessionId == sessionId
            && (i.Kind == AgentIncidentKind.DelegateReleaseUnresolved || i.Kind == AgentIncidentKind.RunnerSlotReleaseIntent)))
            .ShouldBe(0, "no Error and no deferred kill for a session the runner already released");
    }

    [Test]
    [Arguments("kill-fails")]
    [Arguments("read-times-out")]
    [Arguments("release-not-exited")]
    [Arguments("runner-lists-live")]
    public async Task C1499_a_release_that_is_not_confirmed_still_records_the_Error(string failure)
    {
        var runner = new ReleaseEvictingRunner();
        switch (failure)
        {
            case "kill-fails":
                runner.KillAnswer = (id, _) => throw new ConflictException(
                    $"Session '{id:D}' is still live after slot release; custody was retained.", "phone_home_error");
                break;
            case "read-times-out":
                runner.ReadFailure = _ => new TimeoutException("runner get timed out (c1499)");
                break;
            case "release-not-exited":
                runner.KillAnswer = (id, generation) => new(id, false, KillGenerationOutcomes.ExitUnconfirmed, generation);
                break;
            case "runner-lists-live":
                runner.ListsLive = true;
                break;
        }

        await using var h = await CreateReleaseEvictingHarnessAsync(runner);
        var (agentId, sessionId) = await SettleThroughReleaseEvictingRunnerAsync(h, runner);

        await using var verify = CreateContext();
        var agent = await verify.Agents.SingleOrDefaultAsync(a => a.Id == agentId);
        agent.ShouldNotBeNull("an unconfirmed release keeps the process's only owner");
        agent.Status.ShouldBe(AgentStatus.Idle);
        var incident = (await verify.AgentIncidents
            .Where(i => i.AgentId == agentId && i.Kind == AgentIncidentKind.DelegateReleaseUnresolved)
            .ToListAsync()).ShouldHaveSingleItem();
        incident.SessionId.ShouldBe(sessionId);
        incident.Severity.ShouldBe(AlertSeverity.Error);
    }

    // The harness deletes its agent and sessions on dispose, so the caller asserts inside its lifetime.
    private static Task<BridgeQueueHarness> CreateReleaseEvictingHarnessAsync(ReleaseEvictingRunner runner) =>
        ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            ConnectionString = ReplyConnection, AlwaysOn = false,
            ConfigureServices = services => services.AddSingleton<ISessionRunnerClient>(runner),
        });

    private static async Task<(Guid AgentId, Guid SessionId)> SettleThroughReleaseEvictingRunnerAsync(
        BridgeQueueHarness h, ReleaseEvictingRunner runner)
    {
        await using (var db = CreateContext())
            await db.Agents.Where(a => a.Id == h.AgentId).ExecuteUpdateAsync(u => u
                .SetProperty(a => a.IsPoolDelegate, true).SetProperty(a => a.BoardId, (Guid?)null));
        var (task, sessionId) = await SeedDispatchedTaskAsync(h.TempRoot, configure: t =>
        {
            t.AgentId = h.AgentId;
            t.Workspace = WorkspaceMode.Worktree;
        });
        await BindAgentSessionAsync(h.AgentId, sessionId);
        runner.SessionId = sessionId;
        await using var sessionScope = h.Provider.CreateAsyncScope();
        using var factory = new TestScopeFactory(configureServices: services =>
        {
            services.AddSingleton(h.Runtime);
            services.AddSingleton<IDelegateSessionStopper>(sessionScope.ServiceProvider.GetRequiredService<AgentSessionService>());
        });
        await SeedTurnAsync(sessionId, DelegationReportFormatter.TaskMarker(task.Id), "Done.");

        await CreateService(factory).OnTurnEndAsync(sessionId, CancellationToken.None);

        await using var settled = CreateContext();
        (await settled.AgentTasks.SingleAsync(t => t.Id == task.Id)).Status.ShouldBe(AgentTaskStatus.Succeeded);
        var session = await settled.AgentSessions.SingleAsync(s => s.Id == sessionId);
        runner.Kills.ShouldBe([(sessionId, session.StartedAt)]);
        runner.IdKills.ShouldBeEmpty();
        return (h.AgentId, sessionId);
    }

    /// <summary>
    /// The runner confirms exit for this generation, then evicts the record before the follow-up read.
    /// </summary>
    private sealed class ReleaseEvictingRunner : ISessionRunnerClient
    {
        public Guid SessionId { get; set; }
        public bool ListsLive { get; set; }
        public Func<Guid, DateTime, RunnerKillGenerationResult> KillAnswer { get; set; } =
            (id, generation) => new(id, true, KillGenerationOutcomes.Killed, generation);
        public Func<Guid, Exception> ReadFailure { get; set; } =
            id => new RunnerProblemException(404, $"Session '{id}' was not found.", "not_found");
        public List<(Guid, DateTime)> Kills { get; } = [];
        public List<Guid> IdKills { get; } = [];
        public List<Guid> Reads { get; } = [];

        public Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SessionRunnerSessionDto>>(ListsLive
                ? [new SessionRunnerSessionDto(SessionId, 4242, DateTime.UtcNow, "Running", null, AgentExitReason.Unknown, 9)]
                : []);

        public Task<SessionRunnerSessionDto> KillAsync(Guid sessionId, CancellationToken ct)
        {
            IdKills.Add(sessionId);
            throw new NotSupportedException();
        }

        public Task<RunnerKillGenerationResult> KillGenerationAsync(Guid sessionId, DateTime generation, CancellationToken ct)
        {
            Kills.Add((sessionId, generation));
            return Task.FromResult(KillAnswer(sessionId, generation));
        }

        public Task<SessionRunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct)
        {
            Reads.Add(sessionId);
            return sessionId == SessionId ? Task.FromException<SessionRunnerSessionDto>(ReadFailure(sessionId))
                : throw new NotSupportedException();
        }

        public Task<RunnerCapabilitiesDto?> GetCapabilitiesAsync(CancellationToken ct) =>
            Task.FromResult<RunnerCapabilitiesDto?>(new("fake", "fake", "fixture", false,
                Features: [RunnerCapabilityFeatures.SessionGenerationV1]));

        public Task<SessionRunnerSessionDto> StartAsync(Guid sessionId, AgentLaunchSpec spec, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<SessionRunnerBufferDto> GetBufferAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(new SessionRunnerTranscriptDto(sessionId, [], 0));

        public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct) => throw new NotSupportedException();

        public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();

        public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) => throw new NotSupportedException();

        public IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(Guid sessionId, Guid taskId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RunnerTaskConversation>>([]);

        public Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct) =>
            Task.FromResult<RunnerTranscriptRangePage?>(null);

        public Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(HerdrPlacementCheckRequest request, CancellationToken ct) =>
            Task.FromResult(new HerdrPlacementCheckResult("create"));
    }
}
