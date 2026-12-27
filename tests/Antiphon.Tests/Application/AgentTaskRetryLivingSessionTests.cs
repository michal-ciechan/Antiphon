using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Security;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2798. The row of a task's session says that it ended, but its process can still work on its runner. The server
/// gives the task to a second one only by the rule of CARD-2787. Everything here goes through the real composition, so
/// that a caller of any kind meets the refusal.
/// </summary>
[Category("Integration")]
[NotInParallel]
[ClassDataSource<RetryLivingSessionWebAppFactory>(Shared = SharedType.PerClass)]
public sealed class AgentTaskRetryLivingSessionTests(RetryLivingSessionWebAppFactory factory)
{
    private const string A = "runner-a";
    /// <summary>In no configuration.</summary>
    private const string Gone = "runner-gone";

    [Before(Test)]
    public void Reset() => factory.Directory.Reset();

    [Test]
    [Arguments("retry", AgentTaskStatus.Failed, true)]
    [Arguments("retry", AgentTaskStatus.Dispatched, true)]
    [Arguments("retry", AgentTaskStatus.Failed, false)]
    [Arguments("escalate", AgentTaskStatus.Failed, true)]
    public async Task A_process_that_still_lives_keeps_its_task_and_the_named_route_ends_it(
        string verb, AgentTaskStatus status, bool sameGeneration)
    {
        var task = await SeedAsync(A, status);
        factory.Directory.Lists(A, task.SessionId, sameGeneration ? task.StartedAt : task.StartedAt.AddMinutes(-5));

        foreach (var body in new[] { "{}", "{\"acceptUnverifiedRunner\":true}" })
        {
            var refused = await PostAsync(task, verb, body, OperatorToken);

            refused.Status.ShouldBe(HttpStatusCode.Conflict, refused.Text);
            refused.Code.ShouldBe("standing_resume_target_active");
            refused.Text.ShouldContain(task.SessionId.ToString("D"));
            refused.Text.ShouldContain(A);
            refused.Text.ShouldContain(sameGeneration
                ? $"POST /api/sessions/{task.SessionId:D}/kill"
                : $"POST /api/session-runners/{A}/slots/{task.SessionId:D}/release");
        }
        await ShouldBeUntouchedAsync(task);

        if (sameGeneration)
        {
            using var client = factory.CreateClient();
            using var ended = await client.PostAsync($"/api/sessions/{task.SessionId:D}/kill", null);
            ended.IsSuccessStatusCode.ShouldBeTrue(await ended.Content.ReadAsStringAsync());
        }
        else
        {
            // What the route of the release runs; the route itself needs a connected runner.
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await RunnerSlotService.ReleaseAsync(
                factory.Directory, new RunnerSlotStore(db), new EfUnitOfWork(db), A, task.SessionId, "stuck", default);
        }

        var again = await PostAsync(task, verb, "{}");
        again.Status.ShouldBe(HttpStatusCode.OK, again.Text);
        (await TaskAsync(task)).Status.ShouldBe(AgentTaskStatus.Queued);
    }

    /// <summary>Both bodies that the refusal names are sent as they are written.</summary>
    [Test]
    [Arguments("retry", A, false)]
    [Arguments("retry", A, true)]
    [Arguments("retry", Gone, true)]
    [Arguments("escalate", A, false)]
    [Arguments("escalate", A, true)]
    public async Task A_runner_that_cannot_answer_holds_the_task_until_it_does_or_the_operator_accepts(
        string verb, string runner, bool accept)
    {
        var task = await SeedAsync(runner);
        factory.Directory.Silent(runner);

        var refused = await PostAsync(task, verb, "{}");

        refused.Code.ShouldBe(runner == A ? "standing_resume_runner_unavailable" : "standing_resume_runner_unverified", refused.Text);
        refused.Text.ShouldContain($"POST /api/agent-tasks/{task.Id:D}/{verb}");
        await ShouldBeUntouchedAsync(task);
        var bodies = Regex.Matches(refused.Detail, "[{][^}]*[}]").Select(m => m.Value).ToArray();
        bodies.Length.ShouldBe(2);
        (await PostAsync(task, verb, bodies[1])).Code.ShouldBe("operator_token_required");
        await ShouldBeUntouchedAsync(task);
        if (!accept)
            factory.Directory.Reset();

        var sent = accept ? await PostAsync(task, verb, bodies[1], OperatorToken) : await PostAsync(task, verb, bodies[0]);

        sent.Status.ShouldBe(HttpStatusCode.OK, sent.Text);
        (await TaskAsync(task)).Attempt.ShouldBe(2);
        await using var scope = factory.Services.CreateAsyncScope();
        // The process that was left behind is stopped once its runner is back.
        (await RunnerSlotService.HasDeferredKillAsync(
            new RunnerSlotStore(scope.ServiceProvider.GetRequiredService<AppDbContext>()),
            runner, task.SessionId, task.StartedAt, default)).ShouldBe(accept);
    }

    [Test]
    [Arguments("exit-code")]
    [Arguments("signal")]
    [Arguments("seat-release")]
    [Arguments("never-ran")]
    [Arguments("desktop")]
    [Arguments("live-row")]
    public async Task An_ordinary_retry_asks_no_runner(string how)
    {
        var task = await SeedAsync(how == "desktop" ? null : A, edit: (row, session) =>
        {
            if (how == "exit-code") session.ExitCode = 0;
            if (how == "signal") session.ExitSignal = 9;
            if (how == "never-ran") row.AgentSessionId = null;
            if (how == "live-row") session.Status = SessionStatus.Running;
        }, released: how == "seat-release");
        factory.Directory.Silent(A);

        var sent = await PostAsync(task, "retry", "{}");

        sent.Status.ShouldBe(HttpStatusCode.OK, sent.Text);
        factory.Directory.Asked.ShouldBeEmpty();
    }

    /// <summary>A runner that ended a process forgets its exit code, so the row has to keep the confirmed end.</summary>
    [Test]
    [Arguments(SessionStatus.Running)]
    [Arguments(SessionStatus.Failed)]
    public async Task A_delegate_that_was_stopped_properly_can_be_retried_without_its_runner(SessionStatus row)
    {
        var task = await SeedAsync(A, AgentTaskStatus.Working, (_, session) => session.Status = row);
        factory.Directory.Lists(A, task.SessionId, task.StartedAt);
        (await PostAsync(task, "cancel", "{}")).Status.ShouldBe(HttpStatusCode.OK);
        factory.Directory.Silent(A);
        factory.Directory.Asked.Clear();

        var sent = await PostAsync(task, "retry", "{}");

        sent.Status.ShouldBe(HttpStatusCode.OK, sent.Text);
        factory.Directory.Asked.ShouldBeEmpty();
    }

    private string OperatorToken => OperatorTokenFile.ReadOrCreate(factory.OperatorTokenPath);

    private sealed record Seeded(Guid Id, Guid SessionId, DateTime StartedAt, AgentTaskStatus Status);

    private sealed record Answer(HttpStatusCode Status, string Text)
    {
        private JsonElement Problem => JsonSerializer.Deserialize<JsonElement>(Text);
        public string? Code => Problem.TryGetProperty("code", out var code) ? code.GetString() : null;
        public string Detail => Problem.GetProperty("detail").GetString()!;
    }

    private async Task<Answer> PostAsync(Seeded task, string verb, string body, string? token = null)
    {
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/agent-tasks/{task.Id:D}/{verb}")
        {
            Content = new StringContent(body, Encoding.UTF8, new MediaTypeHeaderValue("application/json")),
        };
        if (token is not null)
            request.Headers.Add(OperatorTokenFile.Header, token);
        using var response = await client.SendAsync(request);
        return new(response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private async Task<AgentTask> TaskAsync(Seeded task)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id);
    }

    private async Task ShouldBeUntouchedAsync(Seeded task)
    {
        var row = await TaskAsync(task);
        (row.Status, row.Attempt, row.AgentSessionId, row.ModelLevel, row.EscalatedFrom)
            .ShouldBe((task.Status, 1, (Guid?)task.SessionId, AgentModelLevel.Medium, (AgentModelLevel?)null));
        factory.Directory.Kills.ShouldBeEmpty();
    }

    private async Task<Seeded> SeedAsync(string? runner, AgentTaskStatus status = AgentTaskStatus.Failed,
        Action<AgentTask, AgentSession>? edit = null, bool released = false)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var at = SessionGeneration.Normalize(DateTime.UtcNow.AddMinutes(-10));
        var (id, session, store) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var sessionRow = new AgentSession
        {
            Id = session, DefinitionName = "claude", AgentKind = AgentKind.ClaudeCode, Cwd = Path.GetTempPath(),
            RunnerId = runner, RunnerStoreId = runner is null ? null : store, RunnerCwd = runner is null ? null : "/work",
            Status = SessionStatus.Failed, FailureReason = "connection lost", CreatedAt = at, StartedAt = at, LastSeenAt = at,
        };
        var task = new AgentTask
        {
            Id = id, RootTaskId = id, Title = "retry", Goal = "do it", Role = AgentTaskRole.Code, Kind = AgentTaskKind.Worker,
            AgentKind = AgentKind.ClaudeCode, ModelLevel = AgentModelLevel.Medium, Workspace = WorkspaceMode.Shared,
            WorkingDirectory = Path.GetTempPath(), RunnerId = runner, Status = status, Attempt = 1, MaxAttempts = 3,
            AgentSessionId = session, DispatchedAt = at, CreatedAt = at,
            CompletedAt = status == AgentTaskStatus.Failed ? at.AddMinutes(5) : null,
        };
        edit?.Invoke(task, sessionRow);
        db.AgentSessions.Add(sessionRow);
        db.AgentTasks.Add(task);
        if (released)
            db.RunnerSeatReleases.Add(new RunnerSeatRelease
            {
                Id = Guid.NewGuid(), RunnerId = runner!, RunnerStoreId = store, SessionId = session, AcceptedStartedAt = at,
                TaskId = id, Attempt = 1, SettlementRevision = task.ConcurrencyToken, SettledAt = task.CompletedAt,
                State = RunnerSeatReleaseState.Confirmed, ActionId = Guid.NewGuid(), OutcomeCode = "Released",
                CreatedAt = at, UpdatedAt = at, ConfirmedAt = at.AddMinutes(6),
            });
        await db.SaveChangesAsync();
        return new(id, session, at, status);
    }
}

public sealed class RetryLivingSessionWebAppFactory : AntiphonWebAppFactory
{
    internal OneRunnerDirectory Directory { get; } = new();

    protected override void ApplyTestOverrides(IServiceCollection services)
    {
        services.RemoveAll<IHostedService>();
        services.RemoveAll<ISessionRunnerDirectory>();
        services.AddSingleton<ISessionRunnerDirectory>(Directory);
        services.RemoveAll<ISessionRunnerClient>();
        services.AddSingleton(Directory.Remote);
        services.PostConfigure<PhoneHomeRunnerSettings>(settings =>
        {
            settings.Enabled = true;
            settings.AllowedRunnerId = "runner-a";
            settings.AllowDelegatedTasks = true;
            settings.HostWorkspaceRoot = Path.GetTempPath();
            settings.CallbackOrigin = "http://127.0.0.1:1";
            settings.SharedSecret = new string('x', 64);
            settings.ClaudeAuthProbeEnabled = false;
        });
    }

    /// <summary>A remote runner that holds at most one process, and answers or does not.</summary>
    internal sealed class OneRunnerDirectory : ISessionRunnerDirectory
    {
        private readonly RemoteRunner _remote = new();
        public ISessionRunnerClient Remote => _remote;
        private readonly ConcurrentDictionary<string, bool> _silent = new();

        public ConcurrentQueue<string> Asked { get; } = new();
        public ConcurrentQueue<Guid> Kills => _remote.Kills;

        public void Reset()
        {
            _silent.Clear();
            Asked.Clear();
            Kills.Clear();
            _remote.Sessions = [];
        }

        public void Silent(string runner) => _silent[runner] = true;

        public void Lists(string runner, Guid session, DateTime generation) => _remote.Sessions =
            [new(session, 1, generation, "Running", null, AgentExitReason.Unknown, 0) { AcceptedStartedAt = generation }];

        public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct)
        {
            Asked.Enqueue(runnerId!);
            return Task.FromResult<RunnerInventory>(_silent.ContainsKey(runnerId!)
                ? new RunnerInventory.Unavailable("disconnected") : new RunnerInventory.Available(_remote.Sessions));
        }

        public ISessionRunnerClient Local { get; } = new RefusingSessionRunnerClient();
        public ISessionRunnerClient Resolve(string? runnerId) => runnerId is null ? Local
            : _silent.ContainsKey(runnerId) ? throw new HttpRequestException("connection lost") : _remote;
        public IReadOnlyList<string> KnownRunnerIds => [PhoneHomeProtocol.LocalRunnerId, "runner-a"];
        public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) => Task.FromResult<SessionRunnerOwner?>(null);
        public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult<SessionRunnerBinding>(SessionRunnerBinding.Local.Instance);
        public Guid? GetLiveStoreId(string? runnerId) => null;
    }

    /// <summary>As the runner: a kill of another generation does nothing, and a process that ended is forgotten.</summary>
    private sealed class RemoteRunner : ISessionRunnerClient
    {
        public IReadOnlyList<SessionRunnerSessionDto> Sessions { get; set; } = [];
        public ConcurrentQueue<Guid> Kills { get; } = new();

        public Task<RunnerKillGenerationResult> KillGenerationAsync(Guid sessionId, DateTime expected, CancellationToken ct)
        {
            Kills.Enqueue(sessionId);
            var held = Sessions.SingleOrDefault(s => s.SessionId == sessionId);
            if (held is null)
                return Task.FromResult(new RunnerKillGenerationResult(sessionId, false, KillGenerationOutcomes.Missing));
            if (!SessionGeneration.Equal(held.AcceptedStartedAt!.Value, expected))
                return Task.FromResult(new RunnerKillGenerationResult(sessionId, false, KillGenerationOutcomes.Mismatch));
            Sessions = [];
            return Task.FromResult(new RunnerKillGenerationResult(sessionId, true, KillGenerationOutcomes.Killed, expected));
        }

        public Task<SessionRunnerSessionDto> ReleaseSlotAsync(Guid sessionId, string reason, CancellationToken ct)
        {
            var held = Sessions.SingleOrDefault(s => s.SessionId == sessionId);
            Sessions = [];
            return Task.FromResult(new SessionRunnerSessionDto(sessionId, held?.Pid, DateTime.UtcNow, "Exited", null,
                AgentExitReason.Unknown, 0) { AcceptedStartedAt = held?.AcceptedStartedAt });
        }

        public Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct) => Task.FromResult(Sessions);
        public Task<SessionRunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct) => throw Forgotten;
        public Task<SessionRunnerBufferDto> GetBufferAsync(Guid sessionId, CancellationToken ct) => throw Forgotten;
        public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct) => throw Forgotten;
        public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid sessionId, CancellationToken ct) => throw Forgotten;
        public Task<SessionRunnerSessionDto> KillAsync(Guid sessionId, CancellationToken ct) => throw Forgotten;
        public Task<SessionRunnerSessionDto> StartAsync(Guid sessionId, AgentLaunchSpec spec, CancellationToken ct) =>
            throw new InvalidOperationException("nothing is launched here");
        public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct) => throw Forgotten;
        public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) => Task.CompletedTask;
        public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) => Task.CompletedTask;
        public IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(CancellationToken ct) => throw Forgotten;

        private static RunnerProblemException Forgotten => new(404, "The runner does not hold this session.", "not_found");
    }
}
