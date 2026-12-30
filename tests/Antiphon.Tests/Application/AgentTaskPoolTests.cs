using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Net;
using System.Text.Json;
using Npgsql;
using Antiphon.Server.Api.Endpoints;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;
using CheckpointTool = Antiphon.Checkpoints;

namespace Antiphon.Tests.Application;

/// <summary>
/// The warm-agent pool: settled delegates get reused instead of paying a cold start per task.
///
/// The load-bearing behaviours: a reused session's BEARER keeps working (the token hash moves to
/// the new task, because a live process's environment cannot change), unrelated work gets a focused
/// /compact BEFORE its brief, a busy pinned agent is waited for (delivering mid-task would corrupt
/// both correlations), and the janitor keeps "warm Claudes" a bounded trade, not a leak.
///
/// A tick and the pool sweeps read every row of the database, so each case has a database of its own
/// (<see cref="CaseDatabase"/>, or a schema it opens itself). a_tick_serves_its_task_beside_the_rows_of_other_work puts the
/// rows of other work there on purpose.
/// </summary>
[Category("Integration")]
public class AgentTaskPoolTests
{
    private CaseDatabase? _database;

    [Before(Test)]
    public void OpenDatabase() => _database = CaseDatabase.Open();

    [After(Test)]
    public async Task CloseDatabaseAsync()
    {
        if (_database is not null)
            await _database.DisposeAsync();
    }

    [Test]
    public async Task a_dispatched_pool_delegate_remains_boardless_after_agent_board_backfill()
    {
        using var workspace = new TempWorkspace();
        var (dispatcher, _, _) = CreateHarness();
        var shortId = Guid.NewGuid().ToString("N")[..8];
        var worktreePath = Path.Combine(workspace.Path, "worktrees", $"card-task-{shortId}");
        var task = await SeedQueuedTaskAsync(
            workspace.Path,
            AgentModelLevel.Medium,
            worktreePath: worktreePath);

        await dispatcher.TickAsync(CancellationToken.None);

        await using (var db = CreateContext())
        {
            var dispatched = await db.AgentTasks.SingleAsync(t => t.Id == task.Id);
            dispatched.AgentId.ShouldNotBeNull();
            var poolAgent = await db.Agents.SingleAsync(a => a.Id == dispatched.AgentId!.Value);
            poolAgent.IsPoolDelegate.ShouldBeTrue();
            poolAgent.BoardId.ShouldBeNull();

            await CreateAgentService(db).EnsureAgentBoardsAsync(CancellationToken.None);
        }

        await using var verify = CreateContext();
        var storedTask = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        (await verify.Agents.SingleAsync(a => a.Id == storedTask.AgentId!.Value)).BoardId.ShouldBeNull();
        var expectedBoardName = $"task-{DelegationReportFormatter.Short(task.Id)}";
        (await verify.Boards.AnyAsync(b => b.Name == expectedBoardName)).ShouldBeFalse();
        (await verify.Projects.AnyAsync(p => p.LocalRepositoryPath == worktreePath)).ShouldBeFalse();
    }

    // ---- reuse -----------------------------------------------------------------------------

    [Test]
    public async Task a_queued_task_takes_over_a_warm_agent_in_its_directory()
    {
        using var workspace = new TempWorkspace();
        var (dispatcher, _, _) = CreateHarness();
        var (agentId, sessionId) = await SeedWarmAgentAsync(
            workspace.Path, AgentModelLevel.Medium, idleMinutes: 3);
        var task = await SeedQueuedTaskAsync(workspace.Path, AgentModelLevel.Medium);

        var result = await dispatcher.TickAsync(CancellationToken.None);

        result.Dispatched.ShouldBe(1);
        await using var verify = CreateContext();
        var dispatched = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        dispatched.Status.ShouldBe(AgentTaskStatus.Dispatched);
        dispatched.AgentId.ShouldBe(agentId, "the warm agent, not a fresh spawn");
        dispatched.AgentSessionId.ShouldBe(sessionId, "the LIVE session — no launch happened");

        var agent = await verify.Agents.SingleAsync(a => a.Id == agentId);
        agent.Status.ShouldBe(AgentStatus.Running);
        agent.PoolIdleSince.ShouldBeNull("claimed out of the pool");

        var brief = await verify.SessionQueuedMessages
            .Where(m => m.AgentSessionId == sessionId).ToListAsync();
        brief.ShouldContain(
            m => m.Body.Contains(DelegationReportFormatter.TaskMarker(task.Id)),
            "the brief rides the queue into the existing session");
    }

    /// <summary>
    /// The other cases have the database to themselves. A live board does not: here another project has a running task, an idle
    /// warm agent and a queued task, all older than ours. One tick serves both queues, each task on the agent of its own
    /// project and directory, and leaves the running task alone.
    /// </summary>
    [Test]
    public async Task a_tick_serves_its_task_beside_the_rows_of_other_work()
    {
        using var workspace = new TempWorkspace();
        using var foreign = new TempWorkspace();
        using var busy = new TempWorkspace();
        var (dispatcher, stopper, _) = CreateHarness();
        var foreignProject = await SeedProjectAsync();
        var (busyAgent, busySession, busyTask) = await SeedDispatchedPoolTaskAsync(
            busy.Path, WorkspaceMode.Shared, worktreePath: null, dispatchedMinutesAgo: 0);
        var (foreignAgent, foreignSession) = await SeedWarmAgentAsync(
            foreign.Path, AgentModelLevel.Medium, idleMinutes: 3, projectId: foreignProject);
        var foreignTask = await SeedQueuedTaskAsync(foreign.Path, AgentModelLevel.Medium, projectId: foreignProject);
        var (agentId, sessionId) = await SeedWarmAgentAsync(workspace.Path, AgentModelLevel.Medium, idleMinutes: 3);
        var task = await SeedQueuedTaskAsync(workspace.Path, AgentModelLevel.Medium);

        var result = await dispatcher.TickAsync(CancellationToken.None);

        (result.Dispatched, result.Failures).ShouldBe((2, 0));
        await using var verify = CreateContext();
        var rows = await verify.AgentTasks.AsNoTracking().ToDictionaryAsync(row => row.Id);
        (rows[task.Id].Status, rows[task.Id].AgentId, rows[task.Id].AgentSessionId)
            .ShouldBe((AgentTaskStatus.Dispatched, agentId, sessionId), "ours, on the warm agent of its directory");
        (rows[foreignTask.Id].Status, rows[foreignTask.Id].AgentId, rows[foreignTask.Id].AgentSessionId)
            .ShouldBe((AgentTaskStatus.Dispatched, foreignAgent, foreignSession), "the foreign task, on the agent of its project");
        (rows[busyTask].Status, rows[busyTask].AgentId, rows[busyTask].AgentSessionId)
            .ShouldBe((AgentTaskStatus.Dispatched, busyAgent, busySession), "the running task is untouched");
        stopper.Killed.ShouldBeEmpty();
    }

    [Test]
    [Arguments("warm", "answered")]
    [Arguments("warm", "timeout-once")]
    [Arguments("warm", "error-once")]
    [Arguments("warm", "reset-once")]
    [Arguments("warm", "silent")]
    [Arguments("warm", "enqueue-fault")]
    [Arguments("terminal", "answered")]
    [Arguments("forged", "answered")]
    public async Task a_checkpoint_starter_uses_the_new_task_after_a_warm_handoff(string worker, string transport)
    {
        using var workspace = new TempWorkspace();
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var connection = schema.ConnectionString;
        var (agentId, sessionId) = await SeedWarmAgentAsync(workspace.Path, AgentModelLevel.Medium, idleMinutes: 3,
            connectionString: connection);
        var (rawToken, hash) = AgentTaskService.NewToken();
        var terminal = worker == "terminal";
        var proveDelivery = worker == "warm" && transport is ("answered" or "enqueue-fault");
        var prior = await SeedSettledTaskOnAsync(agentId, sessionId, workspace.Path, hash, connection);
        await using var verify = CreateContext(connection);
        var generation = (await verify.AgentSessions.AsNoTracking().SingleAsync(row => row.Id == sessionId)).StartedAt;
        IAgentProtocolAdapter? recipient = null;
        await using var queue = proveDelivery ? await BridgeQueueHarness.CreateAsync(new()
        {
            ConnectionString = connection,
            PreserveDatabaseOnDispose = true,
            AttachSessionId = sessionId,
            AttachAgentId = agentId,
            ClaudeDialogObservation = true,
            ConfigureServices = services =>
                services.AddSingleton<IAgentProtocolAdapterFactory>(new WarmRecipientFactory(() => recipient!)),
        }) : null;
        if (queue is not null)
        {
            recipient = queue.Adapter;
            queue.Adapter.AcceptedStartedAt = generation;
            queue.Runtime.SetTestAcceptedStartedAt(sessionId, generation);
        }
        var (dispatcher, _, provider) = CreateHarness(connectionString: connection, configureServices: services =>
        {
            if (queue is not null)
            {
                services.AddSingleton(queue.Queue);
                services.AddSingleton(queue.Runtime);
            }
        });
        await using var services = provider;
        var environment = new Dictionary<string, string>
        {
            ["ANTIPHON_SESSION_ID"] = sessionId.ToString("D"),
            ["ANTIPHON_TASK_TOKEN"] = worker == "forged" ? AgentTaskService.NewToken().Token : rawToken,
            ["ANTIPHON_TASK_ID"] = prior.Id.ToString("D"),
            ["ANTIPHON_API"] = "http://assignment.test",
        };

        AgentTask? assigned = null;
        if (!terminal)
        {
            var next = await SeedQueuedTaskAsync(workspace.Path, AgentModelLevel.Medium,
                rootTaskId: prior.RootTaskId, pinnedAgentId: agentId, connectionString: connection);
            if (queue is not null)
            {
                await verify.AgentTasks.Where(row => row.Id == prior.Id).ExecuteUpdateAsync(set => set
                    .SetProperty(row => row.Status, AgentTaskStatus.Working)
                    .SetProperty(row => row.CompletedAt, (DateTime?)null));
                await verify.Agents.Where(row => row.Id == agentId).ExecuteUpdateAsync(set => set
                    .SetProperty(row => row.Status, AgentStatus.Running)
                    .SetProperty(row => row.PoolIdleSince, (DateTime?)null));
                await queue.InsertStoreVisibleTurnAsync("A's brief", "A's turn");
                await queue.MarkWorkingAsync();

                await dispatcher.DispatchQueuedAsync(CancellationToken.None);
                (await verify.AgentTasks.AsNoTracking().SingleAsync(row => row.Id == next.Id))
                    .Status.ShouldBe(AgentTaskStatus.Queued);
                (await verify.SessionQueuedMessages.AnyAsync(row => row.ExecutionTaskId == next.Id)).ShouldBeFalse();
                queue.Adapter.SubmittedBodies.ShouldBeEmpty();

                await queue.MarkIdleAsync(stopReason: "end_turn");
                await verify.AgentTasks.Where(row => row.Id == prior.Id).ExecuteUpdateAsync(set => set
                    .SetProperty(row => row.Status, AgentTaskStatus.Succeeded)
                    .SetProperty(row => row.CompletedAt, DateTime.UtcNow));
                await verify.Agents.Where(row => row.Id == agentId).ExecuteUpdateAsync(set => set
                    .SetProperty(row => row.Status, AgentStatus.Idle)
                    .SetProperty(row => row.PoolIdleSince, DateTime.UtcNow));
                if (transport == "enqueue-fault")
                {
                    // CARD-2756 requires the runner's same-generation history. Date A's turn
                    // before B is dispatched so its prompt cannot be mistaken for B's.
                    var history = verify.TranscriptEntries.Where(e => e.AgentSessionId == sessionId);
                    await history.ExecuteUpdateAsync(set => set.SetProperty(e => e.Timestamp, e => e.CreatedAt));
                    var entries = (await history.OrderBy(e => e.Sequence).ToListAsync())
                        .Select(e => new SessionRunnerTranscriptEvent(sessionId, e.Sequence, e.Kind, e.Uuid, e.ParentUuid,
                            e.Timestamp, e.Role, e.Text, null, null, null, null, e.StopReason)).ToList();
                    queue.Runner.SetTranscript(new(sessionId, entries, entries[^1].Sequence, AcceptedStartedAt: generation));
                    queue.Queue.BeforeDispatchBriefRowLock = _ => throw new IOException("test enqueue fault after warm dispatch commit");
                }
            }

            await dispatcher.DispatchQueuedAsync(CancellationToken.None);
            var previous = await verify.AgentTasks.AsNoTracking().SingleAsync(task => task.Id == prior.Id);
            previous.Status.ShouldBe(AgentTaskStatus.Succeeded);
            previous.TokenHash.ShouldBeNull();
            assigned = await verify.AgentTasks.AsNoTracking().SingleAsync(task => task.Id == next.Id);
            assigned.Status.ShouldBe(AgentTaskStatus.Dispatched);
            assigned.AgentId.ShouldBe(agentId);
            assigned.AgentSessionId.ShouldBe(sessionId);
            assigned.Attempt.ShouldBe(next.Attempt);
            assigned.TokenHash.ShouldBe(hash);
            if (queue is not null)
            {
                if (transport == "enqueue-fault")
                {
                    (await verify.SessionQueuedMessages.AnyAsync(row => row.ExecutionTaskId == next.Id)).ShouldBeFalse();
                    queue.Adapter.SubmittedBodies.ShouldBeEmpty();
                    (await verify.AgentIncidents.AnyAsync(row => row.SessionId == sessionId
                        && row.Kind == AgentIncidentKind.DeliveryTransportFailed
                        && row.Message.Contains("test enqueue fault after warm dispatch commit"))).ShouldBeTrue();
                    queue.Queue.BeforeDispatchBriefRowLock = null;
                    await using var recovery = queue.Provider.CreateAsyncScope();
                    var sessions = recovery.ServiceProvider.GetRequiredService<AgentSessionService>();
                    await sessions.ResumeInterruptedLaunchAsync(sessionId, agentId, CancellationToken.None);
                    queue.Adapter.Attached.ShouldBeTrue("recovery must attach to the existing session");
                    await sessions.ResumeInterruptedLaunchAsync(sessionId, agentId, CancellationToken.None);
                }
                await queue.Queue.FlushSessionAsync(sessionId, CancellationToken.None);
                var marker = DelegationReportFormatter.TaskMarker(next.Id);
                var brief = (await verify.SessionQueuedMessages
                    .Where(row => row.ExecutionTaskId == next.Id)
                    .ToListAsync()).ShouldHaveSingleItem();
                brief.Body.ShouldContain(marker);
                brief.AgentSessionId.ShouldBe(sessionId);
                brief.CreatedAt.ShouldBeGreaterThanOrEqualTo(assigned.DispatchedAt!.Value);
                brief.DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
                SessionGeneration.Equal(brief.LastDeliveryGeneration, generation).ShouldBeTrue();
                var floor = brief.LastDeliveryBaselineSequence.ShouldNotBeNull();
                var prompts = await verify.TranscriptEntries
                    .Where(row => row.AgentSessionId == sessionId && row.Kind == TranscriptKinds.UserPrompt
                        && row.Text != null && row.Text.Contains(marker))
                    .ToListAsync();
                var prompt = prompts.ShouldHaveSingleItem("the warm recipient must receive exactly one B brief");
                prompt.Sequence.ShouldBeGreaterThan(floor);
                PromptSubmissionMatch.IsCompleteIn(brief.Body, prompt.Text!).ShouldBeTrue();
                queue.Adapter.SubmittedBodies.ShouldHaveSingleItem();
            }
        }
        environment.GetValueOrDefault("ANTIPHON_TASK_ID").ShouldBe(prior.Id.ToString("D"));

        var tool = Directory.CreateDirectory(Path.Combine(workspace.Path, "tool-source")).FullName;
        File.Copy(typeof(CheckpointTool.CheckpointApp).Assembly.Location, Path.Combine(tool, "Antiphon.Checkpoints.dll"));
        var assignmentReads = 0;
        var endpointCalls = 0;
        using var handler = new CheckpointOwnerHttpHandler(async (message, ct) =>
        {
            message.Method.ShouldBe(HttpMethod.Get);
            message.RequestUri!.PathAndQuery.ShouldBe(AgentTaskRoutes.CurrentAssignment);
            var token = message.Headers.GetValues(AgentTaskEndpoints.TokenHeader).Single();
            (token == environment["ANTIPHON_TASK_TOKEN"]).ShouldBeTrue();
            assignmentReads++;
            if (transport == "silent" || (transport == "timeout-once" && assignmentReads == 1))
                throw new TaskCanceledException("synthetic assignment timeout");
            if (transport == "error-once" && assignmentReads == 1)
                return new(HttpStatusCode.InternalServerError);
            if (transport == "reset-once" && assignmentReads == 1)
                throw new HttpRequestException("synthetic reset",
                    new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionReset));

            endpointCalls++;
            await using var scope = provider.CreateAsyncScope();
            var service = scope.ServiceProvider.GetRequiredService<AgentTaskService>();
            var http = new DefaultHttpContext();
            http.Request.Headers[AgentTaskEndpoints.TokenHeader] = token;
            try
            {
                var result = await AgentTaskEndpoints.ReadCurrentAssignmentAsync(http, service, ct);
                var value = ((IValueHttpResult)result).Value;
                return new((HttpStatusCode)((IStatusCodeHttpResult)result).StatusCode!.Value)
                {
                    Content = new StringContent(JsonSerializer.Serialize(value, JsonSerializerOptions.Web)),
                };
            }
            catch (ForbiddenException)
            {
                return new(HttpStatusCode.Forbidden);
            }
        });
        var manifest = new CheckpointTool.CheckpointManifest
        {
            Checkpoints = [new() { Id = "CP-1", After = ["proof"], Command = "true", EstimatedMinutes = 1 }],
        };
        var time = DateTimeOffset.UtcNow;
        var launches = 0;
        using var output = new StringWriter();
        var started = await CheckpointTool.CheckpointApp.StartAsync(manifest, new CheckpointTool.RunRequest { Slots = "off" },
            workspace.Path, output, new CheckpointTool.CheckpointApp.Runtime
            {
                EnvironmentLookup = environment.GetValueOrDefault,
                OwnerHandler = handler,
                OwnerClock = () => time,
                OwnerUncertaintyBudget = TimeSpan.FromSeconds(6),
                // The handler decides when a read times out, not the product's three seconds for one read on a busy host. The
                // six seconds for all reads together stay on the real clock too.
                OwnerDeadline = (_, ct) => CancellationTokenSource.CreateLinkedTokenSource(ct),
                Delay = (span, ct) => { ct.ThrowIfCancellationRequested(); time += span; return Task.CompletedTask; },
                SourceCapture = _ => CheckpointFixtures.CleanSource(),
                SourceBranch = "warm-handoff",
                ToolDirectory = tool,
                Launch = _ => { launches++; return Environment.ProcessId; },
            });

        assignmentReads.ShouldBe(transport is "answered" or "enqueue-fault" ? 1 : 2);
        endpointCalls.ShouldBe(transport == "silent" ? 0 : 1);
        if (terminal || worker == "forged" || transport == "silent")
        {
            started.ExitCode.ShouldBe(terminal ? CheckpointTool.ExitCodes.OwnerEnded : CheckpointTool.ExitCodes.OwnerUnverified);
            output.ToString().ShouldContain(terminal ? "CHECKPOINT owner owner-ended" : "current assignment could not be verified");
            started.RunDirectory.ShouldBeEmpty();
            launches.ShouldBe(0);
            return;
        }

        started.ExitCode.ShouldBe(CheckpointTool.ExitCodes.Green, output.ToString());
        launches.ShouldBe(1);
        var pinned = JsonSerializer.Deserialize<CheckpointTool.RunRequest>(
            File.ReadAllText(Path.Combine(started.RunDirectory, "request.json")), CheckpointTool.CheckpointApp.Json)!;
        pinned.OwnerTaskId.ShouldBe(assigned!.Id.ToString("D"));
        pinned.OwnerAttempt.ShouldBe(assigned.Attempt);
        pinned.OwnerSessionId.ShouldBe(sessionId.ToString("D"));
    }

    private sealed class WarmRecipientFactory(Func<IAgentProtocolAdapter> recipient) : IAgentProtocolAdapterFactory
    {
        public IAgentProtocolAdapter Create(AgentKind kind) => recipient();
    }

    private sealed class CheckpointOwnerHttpHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }

    [Test]
    public async Task requeue_revokes_a_running_checkpoint_and_releases_its_slot()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var (_, stopper, provider) = CreateHarness(connectionString: schema.ConnectionString);
        await using var owned = provider;
        stopper.StopsSessionsIn = null;
        var (agentId, sessionId) = await SeedWarmAgentAsync(workspace.Path, AgentModelLevel.Medium, 0,
            connectionString: schema.ConnectionString);
        var task = await SeedQueuedTaskAsync(workspace.Path, AgentModelLevel.Medium, pinnedAgentId: agentId,
            connectionString: schema.ConnectionString);
        var (token, hash) = AgentTaskService.NewToken();
        await using (var db = CreateContext(schema.ConnectionString))
        {
            var row = await db.AgentTasks.SingleAsync(t => t.Id == task.Id);
            row.AgentSessionId = sessionId;
            row.Status = AgentTaskStatus.Working;
            row.Attempt = 1;
            row.TokenHash = hash;
            await db.SaveChangesAsync();
        }

        var endpointDenied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new CheckpointOwnerHttpHandler(async (request, ct) =>
        {
            request.RequestUri!.PathAndQuery.ShouldBe(AgentTaskRoutes.CurrentAssignment);
            await using var scope = provider.CreateAsyncScope();
            try
            {
                var assignment = await scope.ServiceProvider.GetRequiredService<AgentTaskService>()
                    .ReadCurrentAssignmentAsync(request.Headers.GetValues(AgentTaskEndpoints.TokenHeader).Single(), ct);
                return new(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(assignment, JsonSerializerOptions.Web)),
                };
            }
            catch (ForbiddenException)
            {
                endpointDenied.TrySetResult();
                return new(HttpStatusCode.Forbidden);
            }
        });
        var manifest = new CheckpointTool.CheckpointManifest
        {
            Checkpoints = [new() { Id = "CP-1", After = ["proof"], Command = "true", EstimatedMinutes = 1 }],
        };
        string? EnvironmentValue(string name) => name switch
        {
            "ANTIPHON_TASK_TOKEN" => token,
            "ANTIPHON_TASK_ID" => task.Id.ToString("D"),
            "ANTIPHON_SESSION_ID" => sessionId.ToString("D"),
            "ANTIPHON_API" => "http://assignment.test",
            _ => null,
        };
        var run = CheckpointTool.CheckpointApp.CreateRun(manifest, new CheckpointTool.RunRequest
        {
            OwnerTaskId = task.Id.ToString("D"),
            OwnerSessionId = sessionId.ToString("D"),
            OwnerAttempt = 1,
        }, workspace.Path, new() { SourceCapture = _ => CheckpointFixtures.CleanSource() });
        using var slots = new PidIdempotentSlotHandler();
        using var holder = System.Diagnostics.Process.GetCurrentProcess();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var poll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retryDelay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delays = 0;
        var driver = new FakeDriver();
        driver.When(_ => true, async (_, ct) =>
        {
            entered.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                canceled.TrySetResult();
                throw;
            }
            return new CheckpointTool.DriverResult(0, "", "");
        });
        using var abort = new CancellationTokenSource();
        var execute = CheckpointTool.CheckpointApp.ExecuteAsync(run, abort.Token, new()
        {
            EnvironmentLookup = EnvironmentValue,
            OwnerHandler = handler,
            SourceCapture = _ => CheckpointFixtures.CleanSource(),
            // Without these texts the run starts dotnet --version and reads the checkout.
            HostSnapshotText = "fixture",
            GitSnapshotText = "fixture",
            Driver = driver,
            Slots = new CheckpointTool.BuildSlotClient(slots, "http://slots.test/build-slots", pid: holder.Id,
                processStartUtc: holder.StartTime.ToUniversalTime().ToString("O"),
                owner: (task.Id.ToString("D"), sessionId.ToString("D"))),
            Delay = (_, ct) =>
            {
                if (Interlocked.Increment(ref delays) == 1)
                    return poll.Task.WaitAsync(ct);
                retryDelay.TrySetResult();
                return Task.Delay(Timeout.InfiniteTimeSpan, ct);
            },
        });
        try
        {
            (await HangGuard.ForAsync(Task.WhenAny(entered.Task, execute), "the row driver to start"))
                .ShouldBe(entered.Task, "the granted slot must reach the row driver before requeue");
            slots.LiveCount.ShouldBe(1);
            await using (var scope = provider.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<AgentTaskService>().RetryAsync(task.Id, CancellationToken.None);
            await using (var db = CreateContext(schema.ConnectionString))
            {
                var row = await db.AgentTasks.SingleAsync(t => t.Id == task.Id);
                row.Attempt.ShouldBe(2);
                row.TokenHash.ShouldBe(AgentTaskService.HashToken(AgentTaskService.RawTokens[task.Id]));
                (row.TokenHash == hash).ShouldBeFalse("retry must rotate the credential");
                (await db.AgentSessions.SingleAsync(s => s.Id == sessionId)).Status.ShouldBe(SessionStatus.Running);
            }

            poll.TrySetResult();
            await HangGuard.ForAsync(endpointDenied.Task, "the endpoint to refuse the revoked credential");
            (await HangGuard.ForAsync(Task.WhenAny(canceled.Task, retryDelay.Task), "the driver to be canceled"))
                .ShouldBe(canceled.Task, "the revoked credential must cancel the active driver immediately");
            (await HangGuard.ForAsync(execute, "the revoked run to end")).ShouldBe(CheckpointTool.ExitCodes.OwnerReplaced);
            slots.LiveCount.ShouldBe(0);
            var state = new CheckpointTool.RunStateStore().TryRead(Path.Combine(run, "state.json")).ShouldNotBeNull();
            state.ExitCode.ShouldBe(CheckpointTool.ExitCodes.OwnerReplaced);
            state.Reason.ShouldBe("owner-replaced");
            state.Rows.ShouldHaveSingleItem().ExitCode.ShouldBe(CheckpointTool.ExitCodes.OwnerReplaced);
            File.ReadAllText(Path.Combine(run, "report.md")).ShouldContain("reason=owner-replaced");
        }
        finally
        {
            AgentTaskService.RawTokens.TryRemove(task.Id, out _);
            await abort.CancelAsync();
            await HangGuard.ForAsync(execute, "the aborted run to end");
        }
    }

    [Test]
    public async Task a_warm_agent_reuses_only_a_matching_non_null_project_scope()
    {
        using var workspace = new TempWorkspace();
        var (dispatcher, _, _) = CreateHarness();
        var projectId = await SeedProjectAsync();
        var (agentId, sessionId) = await SeedWarmAgentAsync(
            workspace.Path, AgentModelLevel.Medium, idleMinutes: 3, projectId: projectId);
        var task = await SeedQueuedTaskAsync(
            workspace.Path, AgentModelLevel.Medium, projectId: projectId);

        await dispatcher.TickAsync(CancellationToken.None);

        await using var verify = CreateContext();
        var dispatched = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        dispatched.AgentId.ShouldBe(agentId);
        dispatched.AgentSessionId.ShouldBe(sessionId);
    }

    [Test]
    public async Task a_warm_agent_from_project_a_is_not_reused_for_project_b()
    {
        using var workspace = new TempWorkspace();
        var (dispatcher, _, _) = CreateHarness();
        var projectA = await SeedProjectAsync();
        var projectB = await SeedProjectAsync();
        var (warmAgentId, _) = await SeedWarmAgentAsync(
            workspace.Path, AgentModelLevel.Medium, idleMinutes: 3, projectId: projectA);
        var task = await SeedQueuedTaskAsync(
            workspace.Path, AgentModelLevel.Medium, projectId: projectB);

        await dispatcher.TickAsync(CancellationToken.None);

        await using var verify = CreateContext();
        var dispatched = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        dispatched.AgentId.ShouldNotBe(warmAgentId, "a project-A environment cannot serve project B");
        (await verify.Agents.SingleAsync(a => a.Id == warmAgentId)).Status.ShouldBe(AgentStatus.Idle);
        (await verify.Agents.SingleAsync(a => a.Id == dispatched.AgentId)).PoolProjectId.ShouldBe(projectB);
    }

    [Test]
    public async Task a_project_scoped_warm_agent_is_not_reused_for_an_unscoped_task()
    {
        using var workspace = new TempWorkspace();
        var (dispatcher, _, _) = CreateHarness();
        var projectId = await SeedProjectAsync();
        var (warmAgentId, _) = await SeedWarmAgentAsync(
            workspace.Path, AgentModelLevel.Medium, idleMinutes: 3, projectId: projectId);
        var task = await SeedQueuedTaskAsync(workspace.Path, AgentModelLevel.Medium);

        await dispatcher.TickAsync(CancellationToken.None);

        await using var verify = CreateContext();
        var dispatched = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        dispatched.AgentId.ShouldNotBe(warmAgentId, "a project environment cannot serve global-only work");
        (await verify.Agents.SingleAsync(a => a.Id == dispatched.AgentId)).PoolProjectId.ShouldBeNull();
    }

    [Test]
    public async Task a_fresh_pool_spawn_stamps_inherited_env_onto_the_pool_agent()
    {
        using var workspace = new TempWorkspace();
        var (dispatcher, _, _) = CreateHarness();
        var inherited = AgentLaunchEnv.Serialize(new Dictionary<string, string>
        {
            ["X_LLM_PROJECT"] = "PredictionMarkets",
            ["ANTHROPIC_BASE_URL"] = "http://localhost:10746",
        });
        var task = await SeedQueuedTaskAsync(
            workspace.Path, AgentModelLevel.Medium, inheritedLaunchEnvJson: inherited);

        await dispatcher.TickAsync(CancellationToken.None);

        await using var verify = CreateContext();
        var dispatched = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        dispatched.AgentId.ShouldNotBeNull();
        var poolAgent = await verify.Agents.SingleAsync(a => a.Id == dispatched.AgentId!.Value);
        poolAgent.IsPoolDelegate.ShouldBeTrue();
        AgentLaunchEnv.Parse(poolAgent.LaunchEnvJson)["X_LLM_PROJECT"].ShouldBe("PredictionMarkets");
        AgentLaunchEnv.Parse(poolAgent.LaunchEnvJson)["ANTHROPIC_BASE_URL"].ShouldBe("http://localhost:10746");
    }

    [Test]
    public async Task a_warm_agent_is_not_reused_when_inherited_env_differs()
    {
        using var workspace = new TempWorkspace();
        var (dispatcher, _, _) = CreateHarness();
        var (warmAgentId, _) = await SeedWarmAgentAsync(
            workspace.Path,
            AgentModelLevel.Medium,
            idleMinutes: 3,
            launchEnvJson: AgentLaunchEnv.Serialize(new Dictionary<string, string>
            {
                ["X_LLM_PROJECT"] = "PredictionMarkets",
            }));
        var task = await SeedQueuedTaskAsync(
            workspace.Path,
            AgentModelLevel.Medium,
            inheritedLaunchEnvJson: AgentLaunchEnv.Serialize(new Dictionary<string, string>
            {
                ["X_LLM_PROJECT"] = "Other",
            }));

        await dispatcher.TickAsync(CancellationToken.None);

        await using var verify = CreateContext();
        var dispatched = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        dispatched.AgentId.ShouldNotBe(warmAgentId, "a process launched for one caller env cannot serve another");
        (await verify.Agents.SingleAsync(a => a.Id == warmAgentId)).Status.ShouldBe(AgentStatus.Idle);
        AgentLaunchEnv.Parse(
            (await verify.Agents.SingleAsync(a => a.Id == dispatched.AgentId)).LaunchEnvJson)
            ["X_LLM_PROJECT"].ShouldBe("Other");
    }

    [Test]
    public async Task unrelated_work_compacts_the_session_first_focused_on_the_new_task()
    {
        // The reused context is only an asset for RELATED work. For unrelated work it is baggage —
        // shrink it down to whatever could still help, before the new brief lands.
        // CARD-0117 S3: pinned to ClaudeCode so this is not silently vacuous when Codex/Grok
        // stop receiving a typed /compact.
        using var workspace = new TempWorkspace();
        var (dispatcher, _, _) = CreateHarness();
        var (agentId, sessionId) = await SeedWarmAgentAsync(
            workspace.Path, AgentModelLevel.Medium, idleMinutes: 3, kind: AgentKind.ClaudeCode);
        await SeedSettledTaskOnAsync(agentId, sessionId, workspace.Path, tokenHash: null);
        var task = await SeedQueuedTaskAsync(
            workspace.Path, AgentModelLevel.Medium, goal: "migrate the compose file to Postgres 18",
            kind: AgentKind.ClaudeCode);

        await dispatcher.TickAsync(CancellationToken.None);

        await using var verify = CreateContext();
        var messages = await verify.SessionQueuedMessages
            .Where(m => m.AgentSessionId == sessionId)
            .OrderBy(m => m.CreatedAt).ThenBy(m => m.Id)
            .ToListAsync();

        messages.Count.ShouldBe(2);
        messages[0].Body.ShouldStartWith("/compact");
        messages[0].Body.ShouldContain("migrate the compose file", customMessage:
            "the compaction is FOCUSED on the incoming work, not a generic squeeze");
        messages[0].Body.Contains('\n').ShouldBeFalse("a slash command must be a single line");
        messages[1].Body.ShouldContain(DelegationReportFormatter.TaskMarker(task.Id));
        messages[1].Body.ShouldNotContain(DelegationReportFormatter.UnrelatedWorkRefocusLine);
    }

    [Test]
    public async Task unrelated_codex_reuse_enqueues_one_marked_brief_with_the_refocus_line()
    {
        // CARD-0117 S3: Codex records a typed /compact as a work turn (session 51ee57fc). The
        // reuse path must not send one; the refocus note folds into the marked brief instead.
        using var workspace = new TempWorkspace();
        var (dispatcher, _, _) = CreateHarness();
        var (agentId, sessionId) = await SeedWarmAgentAsync(
            workspace.Path, AgentModelLevel.Medium, idleMinutes: 3, kind: AgentKind.Codex);
        await SeedSettledTaskOnAsync(agentId, sessionId, workspace.Path, tokenHash: null);
        var task = await SeedQueuedTaskAsync(
            workspace.Path, AgentModelLevel.Medium, goal: "migrate the compose file to Postgres 18",
            kind: AgentKind.Codex);

        await dispatcher.TickAsync(CancellationToken.None);

        await using var verify = CreateContext();
        (await verify.AgentTasks.SingleAsync(t => t.Id == task.Id)).AgentSessionId.ShouldBe(sessionId);
        var messages = await verify.SessionQueuedMessages
            .Where(m => m.AgentSessionId == sessionId)
            .OrderBy(m => m.CreatedAt).ThenBy(m => m.Id)
            .ToListAsync();

        messages.Count.ShouldBe(1, "Codex reuse is one marked brief, not compact-then-brief");
        messages[0].Body.ShouldContain(DelegationReportFormatter.TaskMarker(task.Id));
        messages[0].Body.ShouldNotStartWith("/");
        messages.ShouldNotContain(m => m.Body.StartsWith("/compact"));
        // D2: the refocus line lives in BuildBrief, never in the pointer. Codex's conservative
        // spill means the queued body is usually the pointer; the spill file is BuildBrief.
        if (messages[0].Body.Contains("YOUR BRIEF IS NOT IN THIS MESSAGE", StringComparison.Ordinal))
        {
            var spill = Path.Combine(
                workspace.Path, ".antiphon",
                $"task-{DelegationReportFormatter.Short(task.Id)}-brief.md");
            File.Exists(spill).ShouldBeTrue();
            File.ReadAllText(spill).ShouldContain(DelegationReportFormatter.UnrelatedWorkRefocusLine);
        }
        else
        {
            messages[0].Body.ShouldContain(DelegationReportFormatter.UnrelatedWorkRefocusLine);
        }
    }

    [Test]
    public async Task a_follow_up_in_the_same_run_keeps_the_context_uncompacted()
    {
        // Same run = the old context IS the value being reused. Compacting it away would defeat
        // the entire point of sending follow-up work to the same agent.
        using var workspace = new TempWorkspace();
        var (dispatcher, _, _) = CreateHarness();
        var (agentId, sessionId) = await SeedWarmAgentAsync(
            workspace.Path, AgentModelLevel.Medium, idleMinutes: 0, reservedForRoot: null);
        var prior = await SeedSettledTaskOnAsync(agentId, sessionId, workspace.Path, tokenHash: null);
        await MarkReservedAsync(agentId, prior.RootTaskId);
        var task = await SeedQueuedTaskAsync(
            workspace.Path, AgentModelLevel.Medium, rootTaskId: prior.RootTaskId);

        await dispatcher.TickAsync(CancellationToken.None);

        await using var verify = CreateContext();
        (await verify.AgentTasks.SingleAsync(t => t.Id == task.Id)).AgentId.ShouldBe(agentId);
        var messages = await verify.SessionQueuedMessages
            .Where(m => m.AgentSessionId == sessionId).ToListAsync();
        messages.Count.ShouldBe(1, "no /compact — the brief goes straight in");
        messages[0].Body.ShouldContain(DelegationReportFormatter.TaskMarker(task.Id));
    }

    [Test]
    public async Task the_reused_sessions_bearer_token_now_resolves_to_the_new_task()
    {
        // A live process's environment cannot change, so the delegate keeps presenting the OLD
        // task's token. Without the rebind, a reused sub-orchestrator's children would all parent
        // to a settled task — silently corrupting lineage, budgets, and reply routing.
        using var workspace = new TempWorkspace();
        var (dispatcher, _, provider) = CreateHarness();
        var (agentId, sessionId) = await SeedWarmAgentAsync(
            workspace.Path, AgentModelLevel.Medium, idleMinutes: 3);
        const string rawToken = "raw-token-held-by-the-live-session";
        var prior = await SeedSettledTaskOnAsync(
            agentId, sessionId, workspace.Path, tokenHash: AgentTaskService.HashToken(rawToken));
        var task = await SeedQueuedTaskAsync(workspace.Path, AgentModelLevel.Medium);

        await dispatcher.TickAsync(CancellationToken.None);

        await using var scope = provider.CreateAsyncScope();
        var caller = await scope.ServiceProvider.GetRequiredService<AgentTaskService>()
            .AuthenticateAsync(rawToken, CancellationToken.None);
        caller.Task!.Id.ShouldBe(task.Id, "the bearer the session holds must mean the CURRENT work");

        await using var verify = CreateContext();
        (await verify.AgentTasks.SingleAsync(t => t.Id == prior.Id)).TokenHash
            .ShouldBeNull("two rows resolving one bearer would make authentication ambiguous");
    }

    // ---- selection guards ------------------------------------------------------------------

    [Test]
    public async Task a_warm_agent_reserved_for_another_run_is_not_taken_inside_the_window()
    {
        using var workspace = new TempWorkspace();
        var (dispatcher, _, _) = CreateHarness();
        var (agentId, _) = await SeedWarmAgentAsync(
            workspace.Path, AgentModelLevel.Medium, idleMinutes: 0, reservedForRoot: Guid.NewGuid());
        var task = await SeedQueuedTaskAsync(workspace.Path, AgentModelLevel.Medium);

        await dispatcher.TickAsync(CancellationToken.None);

        await using var verify = CreateContext();
        var agent = await verify.Agents.SingleAsync(a => a.Id == agentId);
        agent.PoolIdleSince.ShouldNotBeNull("still warm — reserved for the run that just used it");
        (await verify.AgentTasks.SingleAsync(t => t.Id == task.Id)).AgentId
            .ShouldNotBe(agentId, "the task got a different (fresh) agent instead");
    }

    [Test]
    public async Task the_reservation_expires_and_the_agent_serves_anyone()
    {
        using var workspace = new TempWorkspace();
        var (dispatcher, _, _) = CreateHarness();
        var (agentId, _) = await SeedWarmAgentAsync(
            workspace.Path, AgentModelLevel.Medium, idleMinutes: 3, reservedForRoot: Guid.NewGuid());
        var task = await SeedQueuedTaskAsync(workspace.Path, AgentModelLevel.Medium);

        await dispatcher.TickAsync(CancellationToken.None);

        await using var verify = CreateContext();
        (await verify.AgentTasks.SingleAsync(t => t.Id == task.Id)).AgentId
            .ShouldBe(agentId, "past the reservation window the pool is first come, first served");
    }

    [Test]
    public async Task a_warm_agent_at_the_wrong_tier_is_not_reused()
    {
        // --model was fixed at the warm agent's launch. Handing haiku work a warm fable (or the
        // reverse) would silently break the cost ladder the whole feature exists to enforce.
        using var workspace = new TempWorkspace();
        var (dispatcher, _, _) = CreateHarness();
        var (agentId, _) = await SeedWarmAgentAsync(
            workspace.Path, AgentModelLevel.Frontier, idleMinutes: 3);
        var task = await SeedQueuedTaskAsync(workspace.Path, AgentModelLevel.Low);

        await dispatcher.TickAsync(CancellationToken.None);

        await using var verify = CreateContext();
        (await verify.AgentTasks.SingleAsync(t => t.Id == task.Id)).AgentId.ShouldNotBe(agentId);
    }

    [Test]
    public async Task a_pinned_follow_up_waits_while_its_agent_is_still_working()
    {
        // Delivering the follow-up now would land it BETWEEN the running task's turns and corrupt
        // both correlations — the task waits for the settle → pool handshake.
        using var workspace = new TempWorkspace();
        var (dispatcher, _, _) = CreateHarness();
        var (agentId, _) = await SeedWarmAgentAsync(workspace.Path, AgentModelLevel.Medium, idleMinutes: 0);
        await using (var db = CreateContext())
        {
            var agent = await db.Agents.SingleAsync(a => a.Id == agentId);
            agent.Status = AgentStatus.Running;
            agent.PoolIdleSince = null;
            await db.SaveChangesAsync();
        }
        var task = await SeedQueuedTaskAsync(
            workspace.Path, AgentModelLevel.Medium, pinnedAgentId: agentId);

        await dispatcher.TickAsync(CancellationToken.None);

        await using var verify = CreateContext();
        (await verify.AgentTasks.SingleAsync(t => t.Id == task.Id)).Status
            .ShouldBe(AgentTaskStatus.Queued, "still queued — it runs when its agent goes warm");
        var pinned = await verify.Agents.SingleAsync(a => a.Id == agentId);
        var held = await verify.AgentTaskEvents
            .Where(e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Held)
            .ToListAsync();
        held.Count.ShouldBe(1);
        held[0].Detail.ShouldBe(DispatchHoldDetails.PinnedAgentNoOpenTask(pinned.Name, pinned.Status, pinned.Id));
        held[0].Detail.ShouldContain($"/api/agents/{agentId:D}/stop");
    }

    // ---- CARD-0537: WaitForAgent is a traced hold -------------------------------------------

    [Test]
    public async Task a_follow_up_behind_a_blocked_task_writes_one_held_event_naming_it()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var cs = schema.ConnectionString;
        var (dispatcher, stopper, _) = CreateHarness(connectionString: cs);
        var seeded = await SeedFollowUpBehindBlockedAsync(workspace.Path, cs);

        AgentTaskDispatcher.TickResult? last = null;
        for (var i = 0; i < 3; i++)
            last = await dispatcher.TickAsync(CancellationToken.None);

        last!.Dispatched.ShouldBe(0);
        stopper.Killed.ShouldBeEmpty();
        await using var verify = CreateContext(cs);
        (await verify.AgentTasks.SingleAsync(t => t.Id == seeded.FollowUp.Id)).Status
            .ShouldBe(AgentTaskStatus.Queued);
        var held = await HeldAsync(verify, seeded.FollowUp.Id);
        held.Count.ShouldBe(1);
        held[0].Detail.ShouldContain(seeded.AgentName);
        held[0].Detail.ShouldContain(DelegationReportFormatter.Short(seeded.Blocked.Id));
        held[0].Detail.ShouldContain("Blocked");
        held[0].Detail.ShouldContain("delegate reply");
        held[0].Detail.ShouldBe(DispatchHoldDetails.PinnedAgentParkedOn(
            seeded.AgentName, DelegationReportFormatter.Short(seeded.Blocked.Id), AgentTaskStatus.Blocked));
    }

    [Test]
    public async Task the_hold_retraces_on_reply_and_releases_on_settle()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var cs = schema.ConnectionString;
        var (dispatcher, _, _) = CreateHarness(connectionString: cs);
        var seeded = await SeedFollowUpBehindBlockedAsync(workspace.Path, cs);

        await dispatcher.TickAsync(CancellationToken.None);

        await using (var db = CreateContext(cs))
        {
            var blocked = await db.AgentTasks.SingleAsync(t => t.Id == seeded.Blocked.Id);
            blocked.Status = AgentTaskStatus.Working;
            await db.SaveChangesAsync();
        }

        await dispatcher.TickAsync(CancellationToken.None);
        await using (var verify = CreateContext(cs))
        {
            var held = await HeldAsync(verify, seeded.FollowUp.Id);
            held.Count.ShouldBe(2);
            held[^1].Detail.ShouldContain("Working");
        }

        await dispatcher.TickAsync(CancellationToken.None);
        await using (var verify = CreateContext(cs))
            (await HeldAsync(verify, seeded.FollowUp.Id)).Count.ShouldBe(2);

        var now = DateTime.UtcNow;
        await using (var db = CreateContext(cs))
        {
            var blocked = await db.AgentTasks.SingleAsync(t => t.Id == seeded.Blocked.Id);
            blocked.Status = AgentTaskStatus.Succeeded;
            var agent = await db.Agents.SingleAsync(a => a.Id == seeded.AgentId);
            agent.Status = AgentStatus.Idle;
            agent.PoolIdleSince = now;
            agent.PoolReservedForRootTaskId = blocked.RootTaskId;
            await db.SaveChangesAsync();
        }

        // A new scope: the previous dispatcher tracked the agent as Running.
        var (released, _, _) = CreateHarness(connectionString: cs);
        var tick = await released.TickAsync(CancellationToken.None);
        tick.Dispatched.ShouldBe(1);
        await using var after = CreateContext(cs);
        (await after.AgentTasks.SingleAsync(t => t.Id == seeded.FollowUp.Id)).Status
            .ShouldBe(AgentTaskStatus.Dispatched);
        (await HeldAsync(after, seeded.FollowUp.Id)).Count.ShouldBe(2);
        var dispatched = await after.AgentTaskEvents
            .SingleAsync(e => e.AgentTaskId == seeded.FollowUp.Id && e.Type == AgentTaskEventType.Dispatched);
        dispatched.Detail.ShouldStartWith("Reused warm delegate");
        dispatched.AgentSessionId.ShouldBe((await after.AgentTasks.SingleAsync(t => t.Id == seeded.FollowUp.Id)).AgentSessionId);
    }

    [Test]
    public async Task a_pinned_agent_running_with_no_open_task_is_a_named_hold()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var cs = schema.ConnectionString;
        var (dispatcher, _, _) = CreateHarness(connectionString: cs);
        var (agentId, _) = await SeedWarmAgentAsync(
            workspace.Path, AgentModelLevel.Medium, idleMinutes: 0, connectionString: cs);
        string agentName;
        await using (var db = CreateContext(cs))
        {
            var agent = await db.Agents.SingleAsync(a => a.Id == agentId);
            agent.Status = AgentStatus.Running;
            agent.PoolIdleSince = null;
            agentName = agent.Name;
            await db.SaveChangesAsync();
        }

        var followUp = await SeedQueuedTaskAsync(
            workspace.Path, AgentModelLevel.Medium, pinnedAgentId: agentId, connectionString: cs);

        for (var i = 0; i < 3; i++)
            await dispatcher.TickAsync(CancellationToken.None);

        await using var verify = CreateContext(cs);
        var held = await HeldAsync(verify, followUp.Id);
        held.Count.ShouldBe(1);
        held[0].Detail.ShouldBe(DispatchHoldDetails.PinnedAgentNoOpenTask(agentName, AgentStatus.Running, agentId));
        held[0].Detail.ShouldContain($"/api/agents/{agentId:D}/stop");
    }

    [Test]
    public async Task a_busy_standing_agent_writes_one_held_event()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var cs = schema.ConnectionString;
        var (dispatcher, _, _) = CreateHarness(connectionString: cs);
        var (agentId, sessionId) = await SeedWarmAgentAsync(
            workspace.Path, AgentModelLevel.Medium, idleMinutes: 0, connectionString: cs);
        AgentTask busy;
        string agentName;
        await using (var db = CreateContext(cs))
        {
            var agent = await db.Agents.SingleAsync(a => a.Id == agentId);
            agent.IsPoolDelegate = false;
            agent.Status = AgentStatus.Running;
            agent.AlwaysOn = true;
            agentName = agent.Name;
            busy = new AgentTask
            {
                Id = Guid.NewGuid(),
                RootTaskId = Guid.NewGuid(),
                Title = "standing occupant",
                Goal = "standing occupant",
                Role = AgentTaskRole.Docs,
                AgentKind = AgentKind.ClaudeCode,
                ModelLevel = AgentModelLevel.Medium,
                // ReadOnly so SerialiseSharedWriters does not hold the follow-up behind this
                // occupant; occupancy for standing reuse is the live session, not the writer lease.
                Workspace = WorkspaceMode.ReadOnly,
                WorkingDirectory = workspace.Path,
                AgentId = agentId,
                AgentSessionId = sessionId,
                Status = AgentTaskStatus.Working,
                DispatchedAt = DateTime.UtcNow.AddMinutes(-5),
                CreatedAt = DateTime.UtcNow.AddMinutes(-6),
            };
            busy.RootTaskId = busy.Id;
            db.AgentTasks.Add(busy);
            await db.SaveChangesAsync();
        }

        var followUp = await SeedQueuedTaskAsync(
            workspace.Path, AgentModelLevel.Medium, pinnedAgentId: agentId, connectionString: cs);

        for (var i = 0; i < 3; i++)
            await dispatcher.TickAsync(CancellationToken.None);

        await using (var verify = CreateContext(cs))
        {
            var held = await HeldAsync(verify, followUp.Id);
            held.Count.ShouldBe(1);
            held[0].Detail.ShouldBe(DispatchHoldDetails.StandingAgentBusy(
                agentName, DelegationReportFormatter.Short(busy.Id), AgentTaskStatus.Working));
        }

        await using (var db = CreateContext(cs))
        {
            var occupant = await db.AgentTasks.SingleAsync(t => t.Id == busy.Id);
            occupant.Status = AgentTaskStatus.Succeeded;
            occupant.CompletedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }

        var (released, _, _) = CreateHarness(connectionString: cs);
        var tick = await released.TickAsync(CancellationToken.None);
        tick.Dispatched.ShouldBe(1);
        await using var after = CreateContext(cs);
        (await after.AgentTasks.SingleAsync(t => t.Id == followUp.Id)).Status
            .ShouldBe(AgentTaskStatus.Dispatched);
        var dispatched = await after.AgentTaskEvents
            .SingleAsync(e => e.AgentTaskId == followUp.Id && e.Type == AgentTaskEventType.Dispatched);
        dispatched.Detail.ShouldStartWith("Delivered into standing agent");
    }

    [Test]
    public async Task blocked_read_only_occupant_keeps_the_shared_follow_up_queued()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var cs = schema.ConnectionString;
        var (dispatcher, _, provider) = CreateHarness(connectionString: cs);
        await using var services = provider;
        var (agentId, sessionId) = await SeedWarmAgentAsync(
            workspace.Path, AgentModelLevel.Medium, idleMinutes: 0, connectionString: cs);
        AgentTask occupant;
        string agentName;
        await using (var db = CreateContext(cs))
        {
            var agent = await db.Agents.SingleAsync(a => a.Id == agentId);
            agent.IsPoolDelegate = false;
            agent.AlwaysOn = true;
            agent.Status = AgentStatus.Running;
            agent.PoolIdleSince = null;
            agentName = agent.Name;
            occupant = new AgentTask
            {
                Id = Guid.NewGuid(),
                Title = "standing occupant",
                Goal = "standing occupant",
                Role = AgentTaskRole.Docs,
                AgentKind = AgentKind.ClaudeCode,
                ModelLevel = AgentModelLevel.Medium,
                Workspace = WorkspaceMode.ReadOnly,
                WorkingDirectory = workspace.Path,
                AgentId = agentId,
                AgentSessionId = sessionId,
                Status = AgentTaskStatus.Blocked,
                DispatchedAt = DateTime.UtcNow.AddMinutes(-5),
                CreatedAt = DateTime.UtcNow.AddMinutes(-6),
            };
            occupant.RootTaskId = occupant.Id;
            db.AgentTasks.Add(occupant);
            await db.SaveChangesAsync();
        }

        var followUp = await SeedQueuedTaskAsync(
            workspace.Path, AgentModelLevel.Medium, pinnedAgentId: agentId, connectionString: cs);

        await dispatcher.TickAsync(CancellationToken.None);

        await using var verify = CreateContext(cs);
        (await verify.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == followUp.Id)).Status
            .ShouldBe(AgentTaskStatus.Queued);
        var held = await HeldAsync(verify, followUp.Id);
        held.Count.ShouldBe(1);
        held[0].Detail.ShouldBe(DispatchHoldDetails.StandingAgentBusy(
            agentName, DelegationReportFormatter.Short(occupant.Id), AgentTaskStatus.Blocked));
    }

    [Test]
    public async Task settled_credential_is_rebound_before_the_follow_up_starts()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var cs = schema.ConnectionString;
        var (dispatcher, _, provider) = CreateHarness(connectionString: cs);
        await using var services = provider;
        var (agentId, sessionId) = await SeedWarmAgentAsync(
            workspace.Path, AgentModelLevel.Medium, idleMinutes: 0, connectionString: cs);
        var (rawToken, hash) = AgentTaskService.NewToken();
        AgentTask occupant;
        await using (var db = CreateContext(cs))
        {
            var agent = await db.Agents.SingleAsync(a => a.Id == agentId);
            agent.IsPoolDelegate = false;
            agent.AlwaysOn = true;
            agent.Status = AgentStatus.Running;
            agent.PoolIdleSince = null;
            occupant = new AgentTask
            {
                Id = Guid.NewGuid(),
                Title = "standing occupant",
                Goal = "standing occupant",
                Role = AgentTaskRole.Docs,
                AgentKind = AgentKind.ClaudeCode,
                ModelLevel = AgentModelLevel.Medium,
                Workspace = WorkspaceMode.ReadOnly,
                WorkingDirectory = workspace.Path,
                AgentId = agentId,
                AgentSessionId = sessionId,
                Status = AgentTaskStatus.Succeeded,
                TokenHash = hash,
                DispatchedAt = DateTime.UtcNow.AddMinutes(-5),
                CompletedAt = DateTime.UtcNow.AddMinutes(-1),
                CreatedAt = DateTime.UtcNow.AddMinutes(-6),
            };
            occupant.RootTaskId = occupant.Id;
            db.AgentTasks.Add(occupant);
            await db.SaveChangesAsync();
        }

        var followUp = await SeedQueuedTaskAsync(
            workspace.Path, AgentModelLevel.Medium, pinnedAgentId: agentId, connectionString: cs);

        await dispatcher.TickAsync(CancellationToken.None);

        await using var verify = CreateContext(cs);
        var delivered = await verify.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == followUp.Id);
        delivered.Status.ShouldBe(AgentTaskStatus.Dispatched);
        delivered.AgentSessionId.ShouldBe(sessionId);
        var dispatched = await verify.AgentTaskEvents.AsNoTracking().SingleAsync(
            e => e.AgentTaskId == followUp.Id && e.Type == AgentTaskEventType.Dispatched);
        dispatched.Detail.ShouldStartWith("Delivered into standing agent");
        (await verify.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == occupant.Id)).TokenHash
            .ShouldBeNull();
        delivered.TokenHash.ShouldBe(hash);
        (await verify.AgentTasks.CountAsync(t => t.TokenHash == hash)).ShouldBe(1);

        var environment = new Dictionary<string, string>
        {
            ["ANTIPHON_SESSION_ID"] = sessionId.ToString("D"),
            ["ANTIPHON_TASK_TOKEN"] = rawToken,
            ["ANTIPHON_TASK_ID"] = occupant.Id.ToString("D"),
            ["ANTIPHON_API"] = "http://assignment.test",
        };
        var tool = Directory.CreateDirectory(Path.Combine(workspace.Path, "tool-source")).FullName;
        File.Copy(typeof(CheckpointTool.CheckpointApp).Assembly.Location, Path.Combine(tool, "Antiphon.Checkpoints.dll"));
        using var handler = new CheckpointOwnerHttpHandler(async (message, ct) =>
        {
            message.Method.ShouldBe(HttpMethod.Get);
            message.RequestUri!.PathAndQuery.ShouldBe(AgentTaskRoutes.CurrentAssignment);
            var token = message.Headers.GetValues(AgentTaskEndpoints.TokenHeader).Single();
            (token == rawToken).ShouldBeTrue();
            await using var scope = provider.CreateAsyncScope();
            var service = scope.ServiceProvider.GetRequiredService<AgentTaskService>();
            var http = new DefaultHttpContext();
            http.Request.Headers[AgentTaskEndpoints.TokenHeader] = token;
            try
            {
                var result = await AgentTaskEndpoints.ReadCurrentAssignmentAsync(http, service, ct);
                var value = ((IValueHttpResult)result).Value;
                return new((HttpStatusCode)((IStatusCodeHttpResult)result).StatusCode!.Value)
                {
                    Content = new StringContent(JsonSerializer.Serialize(value, JsonSerializerOptions.Web)),
                };
            }
            catch (ForbiddenException)
            {
                return new(HttpStatusCode.Forbidden);
            }
        });
        var manifest = new CheckpointTool.CheckpointManifest
        {
            Checkpoints = [new() { Id = "CP-1", After = ["proof"], Command = "true", EstimatedMinutes = 1 }],
        };
        var time = DateTimeOffset.UtcNow;
        var launches = 0;
        using var output = new StringWriter();
        var started = await CheckpointTool.CheckpointApp.StartAsync(manifest, new CheckpointTool.RunRequest { Slots = "off" },
            workspace.Path, output, new CheckpointTool.CheckpointApp.Runtime
            {
                EnvironmentLookup = environment.GetValueOrDefault,
                OwnerHandler = handler,
                OwnerClock = () => time,
                OwnerUncertaintyBudget = TimeSpan.FromSeconds(6),
                // The handler decides when a read times out, not the product's three seconds for one read on a busy host. The
                // six seconds for all reads together stay on the real clock too.
                OwnerDeadline = (_, ct) => CancellationTokenSource.CreateLinkedTokenSource(ct),
                Delay = (span, ct) => { ct.ThrowIfCancellationRequested(); time += span; return Task.CompletedTask; },
                SourceCapture = _ => CheckpointFixtures.CleanSource(),
                SourceBranch = "standing-placement",
                ToolDirectory = tool,
                Launch = _ => { launches++; return Environment.ProcessId; },
            });

        started.ExitCode.ShouldBe(CheckpointTool.ExitCodes.Green, output.ToString());
        launches.ShouldBe(1);
        var pinned = JsonSerializer.Deserialize<CheckpointTool.RunRequest>(
            File.ReadAllText(Path.Combine(started.RunDirectory, "request.json")), CheckpointTool.CheckpointApp.Json)!;
        pinned.OwnerTaskId.ShouldBe(delivered.Id.ToString("D"));
        pinned.OwnerAttempt.ShouldBe(delivered.Attempt);
    }

    /// <summary>
    /// The settled bearer is locked before the session KEY SHARE. While placement
    /// waits on that session row, the previous owner's FOR UPDATE is already held
    /// and the agent row is not.
    /// </summary>
    [Test]
    [Timeout(180_000)]
    public async Task standing_placement_locks_the_previous_owner_before_the_session(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var cs = schema.ConnectionString;
        var standing = await SeedSettledStandingAsync(workspace.Path, cs);
        await SeedStandingFollowUpAsync(workspace.Path, standing.AgentId, cs, AgentTaskRole.Check);
        var (dispatcher, _, provider) = CreateHarness(connectionString: cs);
        await using var services = provider;
        await using var holder = await CapacityLockProbe.OpenAsync(cs, ct);
        await using var transaction = await holder.BeginTransactionAsync(ct);
        var holderPid = await CapacityLockProbe.BackendPidAsync(holder, ct);
        Task<AgentTaskDispatcher.TickResult>? tick = null;
        try
        {
            await CapacityLockProbe.HoldRowAsync(holder, transaction, "AgentSessions", standing.SessionId, ct);
            tick = dispatcher.TickAsync(ct);
            var waiter = await CapacityLockProbe.PollBlockedByAsync(
                cs, holderPid, tick, TimeSpan.FromSeconds(60), ct);
            var described = await CapacityLockProbe.DescribePidAsync(cs, waiter, ct);
            described.ShouldContain("FOR KEY SHARE");
            var acquired = await CapacityLockProbe.TryNowaitAsync(cs, "AgentTasks", standing.Occupant.Id, ct);
            acquired.ShouldBeFalse(
                "standing placement must already hold the previous token owner while blocked on the session KEY SHARE");
            var agentFree = await CapacityLockProbe.TryNowaitAsync(cs, "Agents", standing.AgentId, ct);
            agentFree.ShouldBeTrue("the agent row is locked only after the session KEY SHARE");
        }
        finally
        {
            await transaction.RollbackAsync(CancellationToken.None);
            if (tick is not null)
            {
                try { await tick.WaitAsync(TimeSpan.FromSeconds(60), CancellationToken.None); }
                catch (Exception) { }
            }
        }
    }

    /// <summary>
    /// Two Check placers both pass the unlocked occupancy read. After the first
    /// commits, the second stays queued and does not take the bearer.
    /// </summary>
    [Test]
    [Timeout(180_000)]
    public async Task second_specialist_placer_stays_queued_after_the_first_commits(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var cs = schema.ConnectionString;
        var standing = await SeedSettledStandingAsync(workspace.Path, cs);
        var first = await SeedStandingFollowUpAsync(workspace.Path, standing.AgentId, cs, AgentTaskRole.Check);
        var second = await SeedStandingFollowUpAsync(workspace.Path, standing.AgentId, cs, AgentTaskRole.Check);
        var (leftDispatcher, _, leftProvider) = CreateHarness(connectionString: cs);
        var (rightDispatcher, _, rightProvider) = CreateHarness(connectionString: cs);
        await using var leftServices = leftProvider;
        await using var rightServices = rightProvider;
        await using var holder = await CapacityLockProbe.OpenAsync(cs, ct);
        await using var transaction = await holder.BeginTransactionAsync(ct);
        var holderPid = await CapacityLockProbe.BackendPidAsync(holder, ct);
        Task<AgentTaskDispatcher.TickResult>? left = null;
        Task<AgentTaskDispatcher.TickResult>? right = null;
        try
        {
            await CapacityLockProbe.HoldRowAsync(holder, transaction, "AgentSessions", standing.SessionId, ct);
            left = leftDispatcher.TickAsync(ct);
            right = rightDispatcher.TickAsync(ct);
            await WaitForPlacementOverlapAsync(cs, holderPid, left, right, ct);
        }
        finally
        {
            await transaction.RollbackAsync(CancellationToken.None);
        }

        Exception? tickError = null;
        try
        {
            if (left is not null) await left.WaitAsync(TimeSpan.FromSeconds(60), CancellationToken.None);
            if (right is not null) await right.WaitAsync(TimeSpan.FromSeconds(60), CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            tickError = ex;
        }

        await using var verify = CreateContext(cs);
        var rows = await verify.AgentTasks.AsNoTracking()
            .Where(t => t.Id == first.Id || t.Id == second.Id)
            .ToListAsync(ct);
        var dispatched = rows.Where(t => t.Status == AgentTaskStatus.Dispatched).ToList();
        var queued = rows.Where(t => t.Status == AgentTaskStatus.Queued).ToList();
        dispatched.Count.ShouldBe(1,
            "a second placer must stay queued after the first standing placement commits");
        queued.Count.ShouldBe(1);
        dispatched[0].TokenHash.ShouldBe(standing.Hash);
        queued[0].TokenHash.ShouldBeNull();
        (await verify.AgentTasks.AsNoTracking().CountAsync(t => t.TokenHash == standing.Hash, ct)).ShouldBe(1);
        (await verify.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == standing.Occupant.Id, ct)).TokenHash
            .ShouldBeNull();
        var held = await HeldAsync(verify, queued[0].Id);
        held.ShouldContain(e => e.Detail == DispatchHoldDetails.StandingAgentBusy(
            standing.AgentName, DelegationReportFormatter.Short(dispatched[0].Id), AgentTaskStatus.Dispatched));
        if (tickError is not null)
            throw new InvalidOperationException("a placer tick failed after the refusal was recorded", tickError);
    }

    [Test]
    public async Task a_pinned_agent_wait_escalates_through_held_aged()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var cs = schema.ConnectionString;
        var t0 = UtcMs();
        var clock = new FakeTimeProvider(new DateTimeOffset(t0, TimeSpan.Zero));
        var (dispatcher, _, _) = CreateHarness(clock, cs);
        var seeded = await SeedFollowUpBehindBlockedAsync(workspace.Path, cs);

        await dispatcher.TickAsync(CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(299));
        await dispatcher.TickAsync(CancellationToken.None);
        await using (var verify = CreateContext(cs))
            (await AgedAsync(verify, seeded.FollowUp.Id)).Count.ShouldBe(0);

        clock.Advance(TimeSpan.FromSeconds(1));
        await dispatcher.TickAsync(CancellationToken.None);
        await using (var verify = CreateContext(cs))
        {
            var aged = await AgedAsync(verify, seeded.FollowUp.Id);
            aged.Count.ShouldBe(1);
            aged[0].Detail.ShouldStartWith(DispatchHoldDetails.WarningPrefix);
            aged[0].Detail.ShouldContain(seeded.AgentName);
        }

        clock.Advance(TimeSpan.FromSeconds(600));
        await dispatcher.TickAsync(CancellationToken.None);
        await using (var verify = CreateContext(cs))
        {
            var aged = await AgedAsync(verify, seeded.FollowUp.Id);
            aged.Count.ShouldBe(2);
            aged.ShouldContain(e => e.Detail.StartsWith(DispatchHoldDetails.ErrorPrefix, StringComparison.Ordinal));
        }

        clock.Advance(TimeSpan.FromSeconds(100));
        await dispatcher.TickAsync(CancellationToken.None);
        await using var after = CreateContext(cs);
        (await AgedAsync(after, seeded.FollowUp.Id)).Count.ShouldBe(2);
    }

    [Test]
    public async Task a_pinned_warm_agent_with_a_mismatched_scope_relaunches_fresh_and_restamps()
    {
        using var workspace = new TempWorkspace();
        var (dispatcher, _, _) = CreateHarness();
        var projectA = await SeedProjectAsync();
        var projectB = await SeedProjectAsync();
        var (agentId, oldSessionId) = await SeedWarmAgentAsync(
            workspace.Path, AgentModelLevel.Medium, idleMinutes: 3, projectId: projectA);
        var task = await SeedQueuedTaskAsync(
            workspace.Path, AgentModelLevel.Medium, pinnedAgentId: agentId, projectId: projectB);

        await dispatcher.TickAsync(CancellationToken.None);

        await using var verify = CreateContext();
        var dispatched = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        dispatched.AgentId.ShouldBe(agentId, "the pin keeps its pool row");
        dispatched.AgentSessionId.ShouldNotBe(oldSessionId, "a scope mismatch requires a new process");
        (await verify.Agents.SingleAsync(a => a.Id == agentId)).PoolProjectId.ShouldBe(projectB);
        (await verify.SessionQueuedMessages.AnyAsync(m =>
            m.AgentSessionId == oldSessionId && m.Body.Contains(DelegationReportFormatter.TaskMarker(task.Id))))
            .ShouldBeFalse("the stale environment receives no brief");
    }

    // ---- CARD-0221: recovered Worktree delegates are Idle for the janitor, never reused ----

    [Test]
    public async Task a_recovered_worktree_task_marks_its_delegate_for_retirement()
    {
        using var workspace = new TempWorkspace();
        var (dispatcher, stopper, provider) = CreateHarness();
        var shortId = Guid.NewGuid().ToString("N")[..8];
        var worktreePath = Path.Combine(workspace.Path, "worktrees", $"card-task-{shortId}");
        Directory.CreateDirectory(worktreePath);
        var (agentId, sessionId, taskId) = await SeedDispatchedPoolTaskAsync(
            workspace.Path,
            WorkspaceMode.Worktree,
            worktreePath);

        var replies = provider.GetRequiredService<AgentTaskReplyService>();
        await replies.RecoverFromBindRefusalAsync(
            taskId,
            new DelegateBindRefusalEvidence(["abc1234"], null),
            CancellationToken.None);

        await using var verify = CreateContext();
        var agent = await verify.Agents.SingleAsync(a => a.Id == agentId);
        agent.Status.ShouldBe(AgentStatus.Idle, "CARD-0221: the janitor query is Idle + PoolIdleSince");
        agent.PoolIdleSince.ShouldNotBeNull();
        agent.PoolReservedForRootTaskId.ShouldBeNull("not claimable — this is retirement, not a warm pool");
        (await verify.AgentSessions.SingleAsync(s => s.Id == sessionId))
            .Status.ShouldBe(SessionStatus.Running, "CARD-0085: do not kill a live unbound worker");
        (await verify.AgentIncidents.AnyAsync(
            i => i.AgentId == agentId && i.Kind == AgentIncidentKind.DelegateBindRefusalRecovered))
            .ShouldBeTrue();
        var warning = await verify.AgentTaskEvents.SingleAsync(
            e => e.AgentTaskId == taskId && e.Type == AgentTaskEventType.Warning);
        warning.Detail.ShouldContain("zero ingested transcript rows");
        (await verify.AgentTasks.SingleAsync(t => t.Id == taskId)).Result
            .ShouldContain("unbound session");
        stopper.Killed.ShouldNotContain(sessionId);
        _ = dispatcher;
    }

    [Test]
    public async Task a_direct_recovery_with_ingested_rows_states_the_real_count()
    {
        // R-1 / CARD-0551 D-3: RecoverFromBindRefusalAsync is the public contract; when the
        // session already has rows the warning must not claim "zero ingested".
        using var workspace = new TempWorkspace();
        var (_, stopper, provider) = CreateHarness();
        var shortId = Guid.NewGuid().ToString("N")[..8];
        var worktreePath = Path.Combine(workspace.Path, "worktrees", $"card-task-{shortId}");
        Directory.CreateDirectory(worktreePath);
        var (agentId, sessionId, taskId) = await SeedDispatchedPoolTaskAsync(
            workspace.Path,
            WorkspaceMode.Worktree,
            worktreePath);

        await using (var db = CreateContext())
        {
            var at = DateTime.UtcNow.AddMinutes(-3);
            db.TranscriptEntries.AddRange(
                new TranscriptEntry
                {
                    Id = Guid.NewGuid(),
                    AgentSessionId = sessionId,
                    Sequence = 1,
                    Kind = TranscriptKinds.UserPrompt,
                    Uuid = $"c551-{Guid.NewGuid():N}",
                    Role = "user",
                    Text = "the brief",
                    Timestamp = at,
                    CreatedAt = at,
                },
                new TranscriptEntry
                {
                    Id = Guid.NewGuid(),
                    AgentSessionId = sessionId,
                    Sequence = 2,
                    Kind = TranscriptKinds.AssistantText,
                    Uuid = $"c551-{Guid.NewGuid():N}",
                    Role = "assistant",
                    Text = "working",
                    Timestamp = at.AddMinutes(1),
                    CreatedAt = at.AddMinutes(1),
                });
            await db.SaveChangesAsync();
        }

        var replies = provider.GetRequiredService<AgentTaskReplyService>();
        await replies.RecoverFromBindRefusalAsync(
            taskId,
            new DelegateBindRefusalEvidence(["abc1234"], null),
            CancellationToken.None);

        await using var verify = CreateContext();
        var recovered = await verify.AgentTasks.SingleAsync(t => t.Id == taskId);
        recovered.Status.ShouldBe(AgentTaskStatus.Succeeded);
        recovered.Result.ShouldNotBeNull();
        recovered.Result.ShouldContain("2 ingested transcript row(s)");
        recovered.Result.ShouldNotContain("zero ingested");
        var warning = await verify.AgentTaskEvents.SingleAsync(
            e => e.AgentTaskId == taskId && e.Type == AgentTaskEventType.Warning);
        warning.Detail.ShouldContain("2 ingested transcript row(s)");
        warning.Detail.ShouldNotContain("zero ingested");
        stopper.Killed.ShouldNotContain(sessionId);
        _ = agentId;
    }

    [Test]
    public async Task the_janitor_kills_a_recovered_worktree_delegate_after_the_ttl()
    {
        using var workspace = new TempWorkspace();
        var clock = new OffsetTimeProvider(DateTimeOffset.UtcNow);
        var (dispatcher, stopper, _) = CreateHarness(clock);
        var shortId = Guid.NewGuid().ToString("N")[..8];
        var worktreePath = Path.Combine(workspace.Path, "worktrees", $"card-task-{shortId}");
        var (agentId, sessionId) = await SeedRecoveredWorktreeDelegateAsync(
            worktreePath, idleMinutes: 10, withIncident: true);
        await SeedProvedIdleAsync(sessionId);

        // Offset clock is in the graph (CARD-0222). The row itself is already older than PoolIdleRetireMinutes (5).
        clock.Advance(TimeSpan.FromSeconds(1));
        var retired = await dispatcher.RetireIdleWarmAgentsAsync(CancellationToken.None);

        retired.ShouldBeGreaterThanOrEqualTo(1);
        stopper.Killed.ShouldContain(sessionId, "the pool's own KillAsync, after the TTL");
        await using var verify = CreateContext();
        var agent = await verify.Agents.SingleAsync(a => a.Id == agentId);
        agent.Status.ShouldBe(AgentStatus.Stopped, "option (a): keep the row when it carries an incident");
        (await verify.AgentIncidents.AnyAsync(i => i.AgentId == agentId)).ShouldBeTrue();
    }

    [Test]
    public async Task a_recovered_worktree_delegate_is_never_reused_for_a_shared_task()
    {
        using var workspace = new TempWorkspace();
        var (dispatcher, _, _) = CreateHarness();
        var shortId = Guid.NewGuid().ToString("N")[..8];
        var worktreePath = Path.Combine(workspace.Path, "worktrees", $"card-task-{shortId}");
        var (warmAgentId, _) = await SeedRecoveredWorktreeDelegateAsync(
            worktreePath, idleMinutes: 3, withIncident: true);
        var task = await SeedQueuedTaskAsync(workspace.Path, AgentModelLevel.Medium);

        await dispatcher.TickAsync(CancellationToken.None);

        await using var verify = CreateContext();
        var dispatched = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        dispatched.AgentId.ShouldNotBe(warmAgentId, "a worktree delegate is not a Shared-task warm pool");
        (await verify.Agents.SingleAsync(a => a.Id == warmAgentId)).Status.ShouldBe(AgentStatus.Idle);
    }

    [Test]
    public async Task the_janitor_removes_stale_pool_rows_with_ended_sessions()
    {
        using var workspace = new TempWorkspace();
        var (dispatcher, stopper, _) = CreateHarness();
        var keep = new List<Guid>();
        var drop = new List<Guid>();
        var staleSessions = new List<Guid>();
        for (var i = 0; i < 4; i++)
        {
            var seeded = await SeedStalePoolDelegateAsync(workspace.Path, withIncident: true);
            keep.Add(seeded.AgentId);
            staleSessions.Add(seeded.SessionId);
        }
        for (var i = 0; i < 4; i++)
        {
            var seeded = await SeedStalePoolDelegateAsync(workspace.Path, withIncident: false);
            drop.Add(seeded.AgentId);
            staleSessions.Add(seeded.SessionId);
        }

        await dispatcher.RetireIdleWarmAgentsAsync(CancellationToken.None);

        await using var verify = CreateContext();
        foreach (var id in drop)
            (await verify.Agents.AnyAsync(a => a.Id == id)).ShouldBeFalse("incident-free stale rows are junk");
        foreach (var id in keep)
        {
            var row = await verify.Agents.SingleAsync(a => a.Id == id);
            row.Status.ShouldBe(AgentStatus.Stopped);
        }

        foreach (var sid in staleSessions)
            stopper.Killed.ShouldNotContain(sid, "stale sessions are already terminal — reconciler owns Failed/Stopped");
    }

    // ---- the janitor -----------------------------------------------------------------------

    [Test]
    public async Task the_janitor_does_not_retire_a_warm_agent_whose_session_is_mid_turn()
    {
        using var workspace = new TempWorkspace();
        var (dispatcher, stopper, provider) = CreateHarness();
        await using var ownedProvider = provider;
        var (agent, session) = await SeedWarmAgentAsync(workspace.Path, AgentModelLevel.Medium, 120);
        await SeedMidTurnTranscriptAsync(session);
        var before = DateTime.UtcNow.AddMinutes(-1);
        await dispatcher.RetireIdleWarmAgentsAsync(CancellationToken.None);
        stopper.Killed.ShouldNotContain(session);
        await using var db = CreateContext();
        (await db.Agents.SingleAsync(a => a.Id == agent)).PoolIdleSince.ShouldNotBeNull()
            .ShouldBeGreaterThanOrEqualTo(before);
    }

    [Test]
    public async Task the_janitor_retires_it_after_the_turn_ends_and_the_ttl_elapses_again()
    {
        using var workspace = new TempWorkspace();
        var (dispatcher, stopper, provider) = CreateHarness();
        await using var ownedProvider = provider;
        var (agent, session) = await SeedWarmAgentAsync(workspace.Path, AgentModelLevel.Medium, 120);
        await SeedMidTurnTranscriptAsync(session);
        await dispatcher.RetireIdleWarmAgentsAsync(CancellationToken.None);
        stopper.Killed.ShouldNotContain(session);
        await using (var db = CreateContext())
        {
            db.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = session, Sequence = 2,
                Kind = TranscriptKinds.TurnEnd, StopReason = "end_turn", CreatedAt = DateTime.UtcNow,
            });
            await db.Agents.Where(a => a.Id == agent).ExecuteUpdateAsync(u =>
                u.SetProperty(a => a.PoolIdleSince, DateTime.UtcNow.AddMinutes(-120)));
            await db.SaveChangesAsync();
        }
        var (next, nextStopper, nextProvider) = CreateHarness();
        await using var nextOwnedProvider = nextProvider;
        await next.RetireIdleWarmAgentsAsync(CancellationToken.None);
        nextStopper.Killed.ShouldContain(session);
        await using var verify = CreateContext();
        (await verify.Agents.AnyAsync(a => a.Id == agent)).ShouldBeFalse();
    }

    [Test]
    public async Task C1610_Janitor_retains_working_after_full_ttl()
    {
        using var workspace = new TempWorkspace();
        var (dispatcher, stopper, provider) = CreateHarness();
        await using var ownedProvider = provider;
        var (agent, session) = await SeedWarmAgentAsync(workspace.Path, AgentModelLevel.Medium, 120);
        await SeedMidTurnTranscriptAsync(session, DateTime.UtcNow.AddMinutes(-10));
        await dispatcher.RetireIdleWarmAgentsAsync(CancellationToken.None);
        stopper.Killed.ShouldNotContain(session);
        await using var verify = CreateContext();
        (await verify.Agents.AnyAsync(a => a.Id == agent)).ShouldBeTrue();
        (await verify.AgentSessions.SingleAsync(s => s.Id == session)).Status.ShouldBe(SessionStatus.Running);
    }

    [Test]
    public async Task the_per_directory_cap_skips_a_mid_turn_agent()
    {
        using var workspace = new TempWorkspace();
        var (dispatcher, stopper, provider) = CreateHarness();
        await using var ownedProvider = provider;
        var agents = new List<(Guid AgentId, Guid SessionId)>();
        for (var i = 0; i < 5; i++)
            agents.Add(await SeedWarmAgentAsync(workspace.Path, AgentModelLevel.Medium, i));
        // Proved-idle on the four that may be capped. agents[4] stays mid-turn and is skipped.
        for (var i = 0; i < 4; i++)
            await SeedProvedIdleAsync(agents[i].SessionId);
        await SeedMidTurnTranscriptAsync(agents[4].SessionId);
        await dispatcher.RetireIdleWarmAgentsAsync(CancellationToken.None);
        stopper.Killed.ShouldNotContain(agents[4].SessionId);
        stopper.Killed.ShouldContain(agents[3].SessionId);
        stopper.Killed.ShouldContain(agents[2].SessionId);
        await using var verify = CreateContext();
        var ids = agents.Select(a => a.AgentId).ToList();
        (await verify.Agents.CountAsync(a => ids.Contains(a.Id))).ShouldBe(3);
    }

    [Test]
    public async Task a_mid_turn_warm_agent_is_not_reused_by_the_unpinned_shop()
    {
        using var workspace = new TempWorkspace();
        var (dispatcher, _, provider) = CreateHarness();
        await using var ownedProvider = provider;
        var (busy, session) = await SeedWarmAgentAsync(workspace.Path, AgentModelLevel.Medium, 3);
        var (idle, _) = await SeedWarmAgentAsync(workspace.Path, AgentModelLevel.Medium, 4);
        await SeedMidTurnTranscriptAsync(session);
        var task = await SeedQueuedTaskAsync(workspace.Path, AgentModelLevel.Medium);
        (await dispatcher.TryReuseWarmAgentAsync(task, DateTime.UtcNow, CancellationToken.None))
            .ShouldBe(AgentTaskDispatcher.ReuseOutcome.Reused);
        task.AgentId.ShouldBe(idle);
        var second = await SeedQueuedTaskAsync(workspace.Path, AgentModelLevel.Medium);
        (await dispatcher.TryReuseWarmAgentAsync(second, DateTime.UtcNow, CancellationToken.None))
            .ShouldBe(AgentTaskDispatcher.ReuseOutcome.SpawnFresh);
        second.AgentId.ShouldNotBe(busy);
    }

    private static async Task SeedMidTurnTranscriptAsync(Guid session, DateTime? at = null)
    {
        await using var db = CreateContext();
        db.TranscriptEntries.Add(new TranscriptEntry
        {
            Id = Guid.NewGuid(), AgentSessionId = session, Sequence = 1,
            Kind = TranscriptKinds.UserPrompt, Text = "Keep working", CreatedAt = at ?? DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    /// <summary>One TurnEnd, so a real turn-ended session is proved idle.</summary>
    private static async Task SeedProvedIdleAsync(Guid session, string? connectionString = null)
    {
        await using var db = CreateContext(connectionString);
        db.TranscriptEntries.Add(new TranscriptEntry
        {
            Id = Guid.NewGuid(),
            AgentSessionId = session,
            Sequence = 1,
            Kind = TranscriptKinds.TurnEnd,
            StopReason = "end_turn",
            CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    [Test]
    public async Task the_janitor_retires_agents_idle_past_the_ttl()
    {
        using var workspace = new TempWorkspace();
        var (dispatcher, stopper, _) = CreateHarness();
        var (agentId, sessionId) = await SeedWarmAgentAsync(
            workspace.Path, AgentModelLevel.Medium, idleMinutes: 10);
        await SeedProvedIdleAsync(sessionId);

        var retired = await dispatcher.RetireIdleWarmAgentsAsync(CancellationToken.None);

        retired.ShouldBeGreaterThanOrEqualTo(1);
        stopper.Killed.ShouldContain(sessionId, "warmth is memory; a forgotten Claude is a leak");
        await using var verify = CreateContext();
        (await verify.Agents.AnyAsync(a => a.Id == agentId)).ShouldBeFalse();
    }

    [Test]
    public async Task the_janitor_keeps_a_fresh_agent_warm()
    {
        using var workspace = new TempWorkspace();
        var (dispatcher, stopper, _) = CreateHarness();
        var (agentId, sessionId) = await SeedWarmAgentAsync(
            workspace.Path, AgentModelLevel.Medium, idleMinutes: 1);

        await dispatcher.RetireIdleWarmAgentsAsync(CancellationToken.None);

        stopper.Killed.ShouldNotContain(sessionId);
        await using var verify = CreateContext();
        (await verify.Agents.AnyAsync(a => a.Id == agentId)).ShouldBeTrue();
    }

    [Test]
    public async Task the_janitor_enforces_the_per_directory_cap_oldest_first()
    {
        using var workspace = new TempWorkspace();
        var (dispatcher, _, _) = CreateHarness();
        var ids = new List<Guid>();
        for (var i = 0; i < 5; i++)
        {
            // All inside the TTL; idleMinutes spread so "oldest" is unambiguous.
            // TurnEnd keeps the cap's oldest-first retirement: these are proved idle.
            var (id, sessionId) = await SeedWarmAgentAsync(workspace.Path, AgentModelLevel.Medium, idleMinutes: i);
            await SeedProvedIdleAsync(sessionId);
            ids.Add(id);
        }

        var retired = await dispatcher.RetireIdleWarmAgentsAsync(CancellationToken.None);

        retired.ShouldBeGreaterThanOrEqualTo(2, "cap is 3 per directory — our two oldest must go");
        await using var verify = CreateContext();
        (await verify.Agents.AnyAsync(a => a.Id == ids[4])).ShouldBeFalse("idle 4 min — oldest");
        (await verify.Agents.AnyAsync(a => a.Id == ids[3])).ShouldBeFalse("idle 3 min");
        (await verify.Agents.AnyAsync(a => a.Id == ids[0])).ShouldBeTrue("freshest stays");
    }

    // ---- CARD-0691 D-1: the pool-release sweep ----------------------------------------------
    //
    // The sweep walks every pool delegate in the database: Running, no pool state, a live session, a long-settled task.

    [Test]
    public async Task the_release_sweep_pools_a_running_shared_delegate_whose_task_settled_failed()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var (dispatcher, stopper, provider) = CreateHarness(connectionString: schema.ConnectionString);
        await using var ownedProvider = provider;
        var (agentId, sessionId, task) = await SeedUnreleasedDelegateAsync(
            schema.ConnectionString, workspace.Path, AgentTaskStatus.Failed, TimeSpan.FromMinutes(3));

        var acted = await dispatcher.ReleaseUnownedPoolDelegatesAsync(CancellationToken.None);

        acted.ShouldBe(1);
        stopper.Killed.ShouldNotContain(sessionId, "a live Shared delegate is pooled warm, not killed");
        await using var verify = CreateContext(schema.ConnectionString);
        var agent = await verify.Agents.SingleAsync(a => a.Id == agentId);
        agent.Status.ShouldBe(AgentStatus.Idle);
        agent.PoolIdleSince.ShouldNotBeNull();
        agent.PoolReservedForRootTaskId.ShouldBe(task.RootTaskId);
    }

    [Test]
    public async Task an_alias_task_is_killed_on_release_instead_of_pooling()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var cs = schema.ConnectionString;
        var (dispatcher, stopper, provider) = CreateHarness(connectionString: cs);
        await using var ownedProvider = provider;
        var (_, sessionId, _) = await SeedUnreleasedDelegateAsync(
            cs, workspace.Path, AgentTaskStatus.Succeeded, TimeSpan.FromMinutes(3),
            kind: AgentKind.Codex, level: AgentModelLevel.Frontier,
            requestedModelAlias: ModelAlias.Gpt62Astra);

        var acted = await dispatcher.ReleaseUnownedPoolDelegatesAsync(CancellationToken.None);

        acted.ShouldBe(1);
        stopper.Killed.ShouldBe([sessionId],
            "a requested alias is a launch argument; settlement kills that process instead of warming it");
    }

    [Test]
    public async Task a_ladder_task_pools_and_the_next_alias_claim_spawns_fresh()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var cs = schema.ConnectionString;
        var (dispatcher, stopper, provider) = CreateHarness(connectionString: cs);
        await using var ownedProvider = provider;
        var (agentId, sessionId, pooled) = await SeedUnreleasedDelegateAsync(
            cs, workspace.Path, AgentTaskStatus.Succeeded, TimeSpan.FromMinutes(3),
            kind: AgentKind.Codex, level: AgentModelLevel.High);

        var acted = await dispatcher.ReleaseUnownedPoolDelegatesAsync(CancellationToken.None);

        acted.ShouldBe(1);
        stopper.Killed.ShouldNotContain(sessionId);
        var alias = await SeedQueuedTaskAsync(
            workspace.Path, AgentModelLevel.High, rootTaskId: pooled.RootTaskId,
            kind: AgentKind.Codex, connectionString: cs, requestedModelAlias: ModelAlias.Gpt62Astra);
        (await dispatcher.TryReuseWarmAgentAsync(alias, DateTime.UtcNow, CancellationToken.None))
            .ShouldBe(AgentTaskDispatcher.ReuseOutcome.SpawnFresh,
                "an alias claim must not take a warm ladder process");
        alias.AgentId.ShouldBeNull();

        var ladder = await SeedQueuedTaskAsync(
            workspace.Path, AgentModelLevel.High, rootTaskId: pooled.RootTaskId,
            kind: AgentKind.Codex, connectionString: cs);
        (await dispatcher.TryReuseWarmAgentAsync(ladder, DateTime.UtcNow, CancellationToken.None))
            .ShouldBe(AgentTaskDispatcher.ReuseOutcome.Reused,
                "the ladder process stays claimable by a task with no alias");
        ladder.AgentId.ShouldBe(agentId);
    }

    [Test]
    [Arguments(false, null, null, false)]
    [Arguments(false, "gpt-6-astra", null, false)]
    [Arguments(true, "gpt-6-astra", null, false)]
    // A warm process stamped with the previous Frontier slug is not reused after the 6.3 promotion.
    [Arguments(false, "gpt-6.2-astra", null, false)]
    [Arguments(true, "gpt-6.2-astra", null, false)]
    [Arguments(false, "gpt-6.3-astra", null, true)]
    [Arguments(true, "gpt-6.3-astra", null, true)]
    [Arguments(false, "gpt-6.3-astra", "gpt-6.3-astra", false)]
    [Arguments(true, "gpt-6.3-astra", "gpt-6.3-astra", false)]
    public async Task Frontier_Codex_reuse_requires_the_current_launch_model(
        bool pinned, string? launchedModel, string? requestedAlias, bool reuse)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var cs = schema.ConnectionString;
        var (dispatcher, _, provider) = CreateHarness(connectionString: cs);
        await using var ownedProvider = provider;
        var (agentId, sessionId) = await SeedWarmAgentAsync(
            workspace.Path, AgentModelLevel.Frontier, idleMinutes: 10,
            kind: AgentKind.Codex, connectionString: cs, effectiveModelId: launchedModel);
        var task = await SeedQueuedTaskAsync(
            workspace.Path, AgentModelLevel.Frontier, pinnedAgentId: pinned ? agentId : null,
            kind: AgentKind.Codex, connectionString: cs, requestedModelAlias: requestedAlias);

        (await dispatcher.TryReuseWarmAgentAsync(task, DateTime.UtcNow, CancellationToken.None))
            .ShouldBe(reuse ? AgentTaskDispatcher.ReuseOutcome.Reused : AgentTaskDispatcher.ReuseOutcome.SpawnFresh);
        task.AgentSessionId.ShouldBe(reuse ? sessionId : (Guid?)null);
    }

    [Test]
    public async Task a_warm_alias_delegate_is_not_claimed_by_the_next_ladder_task()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var cs = schema.ConnectionString;
        var (dispatcher, _, provider) = CreateHarness(connectionString: cs);
        await using var ownedProvider = provider;
        var (agentId, sessionId) = await SeedWarmAgentAsync(
            workspace.Path, AgentModelLevel.Frontier, idleMinutes: 10,
            kind: AgentKind.Codex, connectionString: cs, effectiveModelId: ModelAlias.Gpt63Astra);
        await SeedTaskOnDelegateAsync(
            cs, agentId, sessionId, workspace.Path, AgentTaskStatus.Succeeded,
            DateTime.UtcNow.AddMinutes(-30), kind: AgentKind.Codex,
            level: AgentModelLevel.Frontier, requestedModelAlias: ModelAlias.Gpt63Astra);
        var ladder = await SeedQueuedTaskAsync(
            workspace.Path, AgentModelLevel.Frontier, kind: AgentKind.Codex, connectionString: cs);

        (await dispatcher.TryReuseWarmAgentAsync(ladder, DateTime.UtcNow, CancellationToken.None))
            .ShouldBe(AgentTaskDispatcher.ReuseOutcome.SpawnFresh,
                "a pool row launched for an alias is not claimable by a ladder task");
        ladder.AgentId.ShouldNotBe(agentId);
    }

    [Test]
    public async Task a_pinned_alias_task_does_not_reuse_its_warm_pool_delegate()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var cs = schema.ConnectionString;
        var (dispatcher, _, provider) = CreateHarness(connectionString: cs);
        await using var ownedProvider = provider;
        var (agentId, _) = await SeedWarmAgentAsync(
            workspace.Path, AgentModelLevel.High, idleMinutes: 10,
            kind: AgentKind.Codex, connectionString: cs);
        var alias = await SeedQueuedTaskAsync(
            workspace.Path, AgentModelLevel.High, pinnedAgentId: agentId,
            kind: AgentKind.Codex, connectionString: cs, requestedModelAlias: ModelAlias.Gpt62Astra);

        (await dispatcher.TryReuseWarmAgentAsync(alias, DateTime.UtcNow, CancellationToken.None))
            .ShouldBe(AgentTaskDispatcher.ReuseOutcome.SpawnFresh,
                "a pinned alias follow-up relaunches so --model is the requested slug");
        alias.AgentId.ShouldBe(agentId, "the pin stays; the spawn path relaunches this row");
        alias.AgentSessionId.ShouldBeNull();
        alias.Status.ShouldBe(AgentTaskStatus.Queued);
        await using var verify = CreateContext(cs);
        (await verify.Agents.AsNoTracking().SingleAsync(a => a.Id == agentId)).Status
            .ShouldBe(AgentStatus.Idle);
    }

    [Test]
    public async Task a_busy_pinned_alias_task_waits_for_its_pool_delegate()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var cs = schema.ConnectionString;
        var (dispatcher, _, provider) = CreateHarness(connectionString: cs);
        await using var ownedProvider = provider;
        var (agentId, sessionId) = await SeedWarmAgentAsync(
            workspace.Path, AgentModelLevel.High, idleMinutes: 0,
            kind: AgentKind.Codex, connectionString: cs);
        await using (var db = CreateContext(cs))
        {
            var agent = await db.Agents.SingleAsync(a => a.Id == agentId);
            agent.Status = AgentStatus.Running;
            agent.PoolIdleSince = null;
            await db.SaveChangesAsync();
        }

        var alias = await SeedQueuedTaskAsync(
            workspace.Path, AgentModelLevel.High, pinnedAgentId: agentId,
            kind: AgentKind.Codex, connectionString: cs, requestedModelAlias: ModelAlias.Gpt62Astra);

        (await dispatcher.TryReuseWarmAgentAsync(alias, DateTime.UtcNow, CancellationToken.None))
            .ShouldBe(AgentTaskDispatcher.ReuseOutcome.WaitForAgent,
                "a busy pinned pool delegate is waited for; an alias must not open a second session on that row");
        alias.AgentId.ShouldBe(agentId);
        alias.AgentSessionId.ShouldBeNull();
        alias.Status.ShouldBe(AgentTaskStatus.Queued);
        await using var verify = CreateContext(cs);
        var pinned = await verify.Agents.AsNoTracking().SingleAsync(a => a.Id == agentId);
        pinned.Status.ShouldBe(AgentStatus.Running);
        pinned.PersistentSessionId.ShouldBe(sessionId.ToString("D"));
        (await verify.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == sessionId)).Status
            .ShouldBe(SessionStatus.Running);
    }

    [Test]
    public async Task a_ladder_task_pinned_to_alias_history_spawns_fresh()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var cs = schema.ConnectionString;
        var (dispatcher, _, provider) = CreateHarness(connectionString: cs);
        await using var ownedProvider = provider;
        var (agentId, sessionId) = await SeedWarmAgentAsync(
            workspace.Path, AgentModelLevel.Frontier, idleMinutes: 10,
            kind: AgentKind.Codex, connectionString: cs, effectiveModelId: ModelAlias.Gpt63Astra);
        await SeedTaskOnDelegateAsync(
            cs, agentId, sessionId, workspace.Path, AgentTaskStatus.Succeeded,
            DateTime.UtcNow.AddMinutes(-30), kind: AgentKind.Codex,
            level: AgentModelLevel.Frontier, requestedModelAlias: ModelAlias.Gpt63Astra);
        var ladder = await SeedQueuedTaskAsync(
            workspace.Path, AgentModelLevel.Frontier, pinnedAgentId: agentId,
            kind: AgentKind.Codex, connectionString: cs);
        ladder.Role = AgentTaskRole.Review;
        await using (var db = CreateContext(cs))
        {
            var row = await db.AgentTasks.SingleAsync(t => t.Id == ladder.Id);
            row.Role = AgentTaskRole.Review;
            await db.SaveChangesAsync();
        }

        (await dispatcher.TryReuseWarmAgentAsync(ladder, DateTime.UtcNow, CancellationToken.None))
            .ShouldBe(AgentTaskDispatcher.ReuseOutcome.SpawnFresh,
                "a Frontier Review pinned to a row that already ran an alias must not inherit that process");
        ladder.AgentId.ShouldBe(agentId, "the pin stays; the spawn path relaunches this row");
        ladder.AgentSessionId.ShouldNotBe(sessionId);
        ladder.AgentSessionId.ShouldBeNull();
        ladder.Status.ShouldBe(AgentTaskStatus.Queued);
        await using var verify = CreateContext(cs);
        (await verify.Agents.AsNoTracking().SingleAsync(a => a.Id == agentId)).Status
            .ShouldBe(AgentStatus.Idle);
        (await verify.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == sessionId)).Status
            .ShouldBe(SessionStatus.Running);
    }

    [Test]
    public async Task the_release_sweep_kills_a_running_worktree_delegate_with_no_open_task()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var (dispatcher, stopper, provider) = CreateHarness(connectionString: schema.ConnectionString);
        await using var ownedProvider = provider;
        var (agentId, sessionId, _) = await SeedUnreleasedDelegateAsync(
            schema.ConnectionString, workspace.Path, AgentTaskStatus.Succeeded, TimeSpan.FromMinutes(3),
            WorkspaceMode.Worktree);

        var acted = await dispatcher.ReleaseUnownedPoolDelegatesAsync(CancellationToken.None);

        acted.ShouldBe(1);
        stopper.Killed.ShouldBe([sessionId]);
        await using var verify = CreateContext(schema.ConnectionString);
        (await verify.AgentSessions.SingleAsync(s => s.Id == sessionId)).Status.ShouldBe(SessionStatus.Stopped);
        (await verify.Agents.AnyAsync(a => a.Id == agentId)).ShouldBeFalse("removed after the stopper ended the session");
    }

    [Test]
    public async Task the_release_sweep_leaves_a_delegate_inside_the_grace()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var (dispatcher, stopper, provider) = CreateHarness(connectionString: schema.ConnectionString);
        await using var ownedProvider = provider;
        var (agentId, sessionId, _) = await SeedUnreleasedDelegateAsync(
            schema.ConnectionString, workspace.Path, AgentTaskStatus.Failed, TimeSpan.FromSeconds(30));

        (await dispatcher.ReleaseUnownedPoolDelegatesAsync(CancellationToken.None)).ShouldBe(0);

        stopper.Killed.ShouldBeEmpty();
        await AssertUntouchedAsync(schema.ConnectionString, agentId, sessionId);
    }

    [Test]
    public async Task the_release_sweep_leaves_a_delegate_with_a_blocked_task()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var (dispatcher, stopper, provider) = CreateHarness(connectionString: schema.ConnectionString);
        await using var ownedProvider = provider;
        var (agentId, sessionId, _) = await SeedUnreleasedDelegateAsync(
            schema.ConnectionString, workspace.Path, AgentTaskStatus.Failed, TimeSpan.FromMinutes(3));
        await SeedTaskOnDelegateAsync(schema.ConnectionString, agentId, sessionId, workspace.Path,
            AgentTaskStatus.Blocked, completedAt: null);

        (await dispatcher.ReleaseUnownedPoolDelegatesAsync(CancellationToken.None)).ShouldBe(0);

        stopper.Killed.ShouldBeEmpty("a Blocked task is a conversation its caller continues");
        await AssertUntouchedAsync(schema.ConnectionString, agentId, sessionId);
    }

    [Test]
    public async Task the_release_sweep_leaves_a_sourced_owner()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var (dispatcher, stopper, provider) = CreateHarness(connectionString: schema.ConnectionString);
        await using var ownedProvider = provider;
        var (agentId, sessionId, _) = await SeedUnreleasedDelegateAsync(
            schema.ConnectionString, workspace.Path, AgentTaskStatus.Failed, TimeSpan.FromMinutes(3),
            WorkspaceMode.Worktree, sourced: true);

        (await dispatcher.ReleaseUnownedPoolDelegatesAsync(CancellationToken.None)).ShouldBe(0);

        stopper.Killed.ShouldBeEmpty("SourceLanding release is receipt-authorized, never this sweep's");
        await AssertUntouchedAsync(schema.ConnectionString, agentId, sessionId);
    }

    [Test]
    public async Task the_release_sweep_defers_a_mid_turn_session_and_refreshes_nothing()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var logs = new List<RecordingLogEntry>();
        var (dispatcher, stopper, provider) = CreateHarness(connectionString: schema.ConnectionString, logs: logs);
        await using var ownedProvider = provider;
        var (agentId, sessionId, _) = await SeedUnreleasedDelegateAsync(
            schema.ConnectionString, workspace.Path, AgentTaskStatus.Failed, TimeSpan.FromMinutes(3));
        await using (var db = CreateContext(schema.ConnectionString))
        {
            db.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = sessionId, Sequence = 1,
                Kind = TranscriptKinds.UserPrompt, Text = "Keep working", CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        (await dispatcher.ReleaseUnownedPoolDelegatesAsync(CancellationToken.None)).ShouldBe(0);

        stopper.Killed.ShouldBeEmpty();
        await AssertUntouchedAsync(schema.ConnectionString, agentId, sessionId);
        logs.Where(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning
                && e.Message.Contains(sessionId.ToString()))
            .ShouldHaveSingleItem().Message.ShouldContain("mid-turn");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task the_janitor_keeps_the_row_when_the_kill_did_not_take(bool silent)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var cs = schema.ConnectionString;
        var (dispatcher, stopper, provider) = CreateHarness(connectionString: cs);
        await using var ownedProvider = provider;
        stopper.StopsSessionsIn = null;
        if (silent) stopper.Throws = new TaskCanceledException("stop deadline");
        var (agentId, sessionId) = await SeedWarmAgentAsync(
            workspace.Path, AgentModelLevel.Medium, idleMinutes: 10, connectionString: cs);
        await SeedProvedIdleAsync(sessionId, cs);

        await dispatcher.RetireIdleWarmAgentsAsync(CancellationToken.None);

        stopper.Killed.ShouldBe([sessionId]);
        await using (var verify = CreateContext(cs))
        {
            var kept = await verify.Agents.SingleOrDefaultAsync(a => a.Id == agentId);
            kept.ShouldNotBeNull("the session is still Running, so the row is its only owner");
            kept.Status.ShouldBe(AgentStatus.Idle);
            kept.PoolKillRetries.ShouldBe(1);
            (await verify.AgentIncidents.AnyAsync(i => i.AgentId == agentId)).ShouldBeFalse(
                "one kill that did not take is a retry, not yet an incident");
        }

        var kills = stopper.Killed.Count(id => id == sessionId);
        for (var pass = 2; pass <= 3; pass++)
        {
            await using (var db = CreateContext(cs))
                await db.Agents.Where(a => a.Id == agentId).ExecuteUpdateAsync(u =>
                    u.SetProperty(a => a.PoolIdleSince, DateTime.UtcNow.AddMinutes(-10)));
            // A fresh scope per pass, as each dispatcher tick gets: a reused context would keep
            // tracking the agent with the previous pass's PoolIdleSince and never see it age.
            var (next, nextStopper, nextProvider) = CreateHarness(connectionString: cs);
            await using var nextOwnedProvider = nextProvider;
            nextStopper.StopsSessionsIn = null;
            nextStopper.Throws = stopper.Throws;
            await next.RetireIdleWarmAgentsAsync(CancellationToken.None);
            kills += nextStopper.Killed.Count(id => id == sessionId);
        }

        kills.ShouldBe(3);
        await using var final = CreateContext(cs);
        var stopped = await final.Agents.SingleAsync(a => a.Id == agentId);
        stopped.Status.ShouldBe(AgentStatus.Stopped, "the retry budget is spent; stop churning, keep the row");
        stopped.PoolKillRetries.ShouldBe(3);
        var incident = (await final.AgentIncidents.Where(i => i.AgentId == agentId).ToListAsync()).ShouldHaveSingleItem();
        incident.Kind.ShouldBe(AgentIncidentKind.DelegateReleaseUnresolved);
        incident.Message.ShouldNotContain("killed");
        incident.Message.ShouldContain("3");
    }

    [Test]
    [Arguments(true, false)]
    [Arguments(false, false)]
    [Arguments(true, true)]
    [Arguments(false, true)]
    public async Task C691_pool_sweeps_preserve_AlwaysOn_and_standing_agents(bool alwaysOn, bool janitor)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var h = await BridgeQueueHarness.CreateAsync(new()
        { AlwaysOn = alwaysOn, ConnectionString = schema.ConnectionString });
        await using (var db = CreateContext(schema.ConnectionString))
        {
            var row = await db.Agents.SingleAsync(a => a.Id == h.AgentId);
            row.IsPoolDelegate = true;
            if (alwaysOn) row.BoardId = null;
            if (janitor)
            {
                row.Status = AgentStatus.Idle;
                row.PoolIdleSince = DateTime.UtcNow.AddHours(-2);
            }
            await db.SaveChangesAsync();
        }
        await SeedTaskOnDelegateAsync(schema.ConnectionString, h.AgentId, h.SessionId, h.TempRoot,
            AgentTaskStatus.Failed, DateTime.UtcNow.AddMinutes(-3));
        var (dispatcher, stopper, provider) = CreateHarness(connectionString: schema.ConnectionString);
        await using var ownedProvider = provider;

        var acted = janitor ? await dispatcher.RetireIdleWarmAgentsAsync(CancellationToken.None)
            : await dispatcher.ReleaseUnownedPoolDelegatesAsync(CancellationToken.None);

        acted.ShouldBe(0);
        stopper.Killed.ShouldBeEmpty();
        await using var verify = CreateContext(schema.ConnectionString);
        (await verify.Agents.AnyAsync(a => a.Id == h.AgentId)).ShouldBeTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C691_stale_sweep_keeps_failed_live_and_missing_session_owners(bool missing)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var (agentId, sessionId, _) = await SeedUnreleasedDelegateAsync(schema.ConnectionString,
            workspace.Path, AgentTaskStatus.Failed, TimeSpan.FromMinutes(3));
        await using (var db = CreateContext(schema.ConnectionString))
        {
            if (missing)
            {
                // A dangling owner pointer must not be mistaken for confirmed process exit.
                sessionId = Guid.NewGuid();
                await db.Agents.Where(a => a.Id == agentId).ExecuteUpdateAsync(u =>
                    u.SetProperty(a => a.PersistentSessionId, sessionId.ToString()));
            }
            else
                await db.AgentSessions.Where(s => s.Id == sessionId).ExecuteUpdateAsync(u =>
                    u.SetProperty(s => s.Status, SessionStatus.Failed));
        }
        var (dispatcher, _, provider) = CreateHarness(connectionString: schema.ConnectionString);
        await using var ownedProvider = provider;
        var runtime = provider.GetRequiredService<AgentSessionRuntime>();
        runtime.Register(sessionId, new Antiphon.Tests.Agents.FakeAgentProtocolAdapter());

        await dispatcher.RetireIdleWarmAgentsAsync(CancellationToken.None);

        await using var verify = CreateContext(schema.ConnectionString);
        (await verify.Agents.AnyAsync(a => a.Id == agentId)).ShouldBeTrue("live or unverified is not gone");
        await runtime.DisposeSessionAsync(sessionId);
    }

    [Test]
    public async Task C691_stale_sweep_keeps_a_failed_remote_owner_before_inventory_recovers()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var host = await PhoneHomeTestHost.StartAsync(connectionString: schema.ConnectionString);
        using var workspace = new TempWorkspace();
        var (agentId, sessionId, _) = await SeedUnreleasedDelegateAsync(schema.ConnectionString,
            workspace.Path, AgentTaskStatus.Failed, TimeSpan.FromMinutes(3));
        await using (var db = CreateContext(schema.ConnectionString))
            await db.AgentSessions.Where(s => s.Id == sessionId).ExecuteUpdateAsync(u => u
                .SetProperty(s => s.Status, SessionStatus.Failed).SetProperty(s => s.RunnerId, host.AllowedRunnerId)
                .SetProperty(s => s.RunnerStoreId, host.StoreId).SetProperty(s => s.RunnerCwd, workspace.Path));
        var (dispatcher, stopper, provider) = CreateHarness(connectionString: schema.ConnectionString,
            configureServices: services =>
            {
                services.AddSingleton<ISessionRunnerDirectory>(host.Directory);
                services.AddSingleton<ISessionRunnerClient>(new BridgeQueueHarness.EmptyRunnerClient());
            });
        await using var ownedProvider = provider;
        var runtime = provider.GetRequiredService<AgentSessionRuntime>();
        runtime.ListLiveSessions().ShouldNotContain(sessionId);
        runtime.IsLiveOrUnknown(sessionId, host.AllowedRunnerId).ShouldBeTrue();

        await dispatcher.RetireIdleWarmAgentsAsync(CancellationToken.None);

        stopper.Killed.ShouldBeEmpty();
        await using var verify = CreateContext(schema.ConnectionString);
        (await verify.Agents.AnyAsync(a => a.Id == agentId)).ShouldBeTrue();
    }

    private static async Task<(Guid AgentId, Guid SessionId, AgentTask Task)> SeedUnreleasedDelegateAsync(
        string connectionString, string directory, AgentTaskStatus status, TimeSpan completedAgo,
        WorkspaceMode workspace = WorkspaceMode.Shared, bool sourced = false,
        AgentKind kind = AgentKind.ClaudeCode, AgentModelLevel level = AgentModelLevel.Medium,
        string? requestedModelAlias = null)
    {
        var sessionId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var name = $"task-{agentId:N}"[..13];
        await using var db = CreateContext(connectionString);
        db.AgentSessions.Add(new AgentSession
        {
            Id = sessionId, DefinitionName = "fake", AgentKind = kind,
            Status = SessionStatus.Running, Cwd = directory, Cols = 120, Rows = 30,
            CreatedAt = now.AddMinutes(-30), StartedAt = now.AddMinutes(-30), LastSeenAt = now,
        });
        // The CARD-0691 shape: alwaysOn off, Running, no PoolIdleSince, alive after its task settled.
        db.Agents.Add(new Agent
        {
            Id = agentId, Name = name, Slug = name, WorkingDirectory = directory,
            Details = "CARD-0691 unreleased pool delegate.", Status = AgentStatus.Running,
            Kind = kind, ModelLevel = level, IsPoolDelegate = true,
            PersistentSessionId = sessionId.ToString("D"), LaunchEnvJson = "{}",
            CreatedAt = now.AddMinutes(-30), UpdatedAt = now.AddMinutes(-30),
        });
        await db.SaveChangesAsync();

        Guid? operationId = null;
        if (sourced)
        {
            var sourceId = Guid.NewGuid();
            db.AgentTasks.Add(new AgentTask
            {
                Id = sourceId, RootTaskId = sourceId, Title = "landed source", Goal = "the landed work",
                Role = AgentTaskRole.Code, ModelLevel = AgentModelLevel.Medium, Workspace = WorkspaceMode.Worktree,
                WorkingDirectory = directory, Status = AgentTaskStatus.Succeeded,
                CreatedAt = now.AddHours(-1), CompletedAt = now.AddMinutes(-50),
            });
            await db.SaveChangesAsync();
            operationId = Guid.NewGuid();
            var sha = new string('a', 40);
            db.AgentTaskLandings.Add(new AgentTaskLanding
            {
                Id = operationId.Value, TaskId = sourceId, CreatedAt = now, UpdatedAt = now,
                RepositoryPath = directory, CommonDirectory = directory, WorktreePath = directory,
                GitDirectory = directory, SourceFullRef = "refs/heads/feat/card-task-c691src",
                OriginalSourceSha = sha, VerifiedSourceSha = sha, TargetFullRef = "refs/heads/master",
                TargetBeforeSha = sha,
            });
            await db.SaveChangesAsync();
        }

        var task = await SeedTaskOnDelegateAsync(connectionString, agentId, sessionId, directory, status,
            now - completedAgo, workspace, operationId, kind, level, requestedModelAlias);
        return (agentId, sessionId, task);
    }

    private static async Task<AgentTask> SeedTaskOnDelegateAsync(
        string connectionString, Guid agentId, Guid sessionId, string directory, AgentTaskStatus status,
        DateTime? completedAt, WorkspaceMode workspace = WorkspaceMode.Shared, Guid? sourceLandingOperationId = null,
        AgentKind kind = AgentKind.ClaudeCode, AgentModelLevel level = AgentModelLevel.Medium,
        string? requestedModelAlias = null)
    {
        var id = Guid.NewGuid();
        var at = completedAt ?? DateTime.UtcNow;
        var task = new AgentTask
        {
            Id = id, RootTaskId = id, Title = "CARD-0691 settled work", Goal = "the settled work",
            Role = sourceLandingOperationId is null ? AgentTaskRole.Docs : AgentTaskRole.Mutation,
            AgentKind = kind, ModelLevel = level, RequestedModelAlias = requestedModelAlias, Workspace = workspace,
            WorkingDirectory = directory, AgentId = agentId, AgentSessionId = sessionId, Status = status,
            SourceLandingOperationId = sourceLandingOperationId,
            SourceLandingSha = sourceLandingOperationId is null ? null : new string('a', 40),
            CreatedAt = at.AddMinutes(-20), DispatchedAt = at.AddMinutes(-19), CompletedAt = completedAt,
        };
        await using var db = CreateContext(connectionString);
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        return task;
    }

    private static async Task AssertUntouchedAsync(string connectionString, Guid agentId, Guid sessionId)
    {
        await using var verify = CreateContext(connectionString);
        var agent = await verify.Agents.SingleAsync(a => a.Id == agentId);
        agent.Status.ShouldBe(AgentStatus.Running);
        agent.PoolIdleSince.ShouldBeNull();
        agent.PoolReservedForRootTaskId.ShouldBeNull();
        (await verify.AgentSessions.SingleAsync(s => s.Id == sessionId)).Status.ShouldBe(SessionStatus.Running);
    }

    // ---- helpers ---------------------------------------------------------------------------

    private static (AgentTaskDispatcher Dispatcher, RecordingSessionStopper Stopper, ServiceProvider Provider)
        CreateHarness(TimeProvider? timeProvider = null, string? connectionString = null,
            List<RecordingLogEntry>? logs = null, Action<IServiceCollection>? configureServices = null)
    {
        // CARD-0691 D-3: kills end the session like the real stopper, so a retired row can go.
        connectionString ??= CaseDatabase.ConnectionString;
        var stopper = new RecordingSessionStopper { StopsSessionsIn = connectionString };
        var services = new ServiceCollection();
        services.AddLogging();
        if (logs is not null)
            services.AddSingleton<Microsoft.Extensions.Logging.ILogger<AgentTaskDispatcher>>(
                new RecordingLogger<AgentTaskDispatcher>(logs));
        services.AddDbContext<AppDbContext>(o => o.UseNpgsql(connectionString));
        services.AddSingleton<IEventBus, MockEventBus>();
        services.AddSingleton(timeProvider ?? TimeProvider.System);
        services.AddSingleton(Options.Create(new SupervisionSettings()));
        services.AddSingleton(Options.Create(new ChannelBridgeSettings()));
        services.AddSingleton(Options.Create(new DelegationSettings
        {
            PoolReservedForCallerMinutes = 2,
            PoolIdleRetireMinutes = 5,
            PoolMaxIdlePerDirectory = 3,
            // No case here is about the dispatch budget.
            MaxConcurrentTasks = 512,
        }));
        // A resolvable definition so the spawn path works when the pool declines a task.
        services.AddOptions<AgentRegistrySettings>().Configure(s =>
        {
            s.DefaultDefinition = "claude";
            s.Definitions["claude"] = new AgentDefinition { Kind = "ClaudeCode", Exe = "claude" };
            s.Definitions["codex"] = new AgentDefinition { Kind = "Codex", Exe = "codex" };
        });
        services.AddSingleton<AgentRegistry>();
        services.AddSingleton<AgentSessionLaunchQueue>();
        services.TryAddScoped<IAgentSessionLaunchQueueStore, AgentSessionLaunchQueueStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddSingleton<AgentSessionRuntime>();
        services.TryAddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
        services.TryAddScoped<ISessionMessageQueueStore, SessionMessageQueueStore>();
        services.AddSingleton<SessionMessageQueueService>();
        services.AddSingleton<IDelegateSessionStopper>(stopper);
        services.AddSingleton<DelegationWorkspaceResolver>();
        services.AddDelegationWorktreeGraph(new GitSettings
        {
            WorktreeBasePath = Path.Combine(Path.GetTempPath(), "antiphon-pool-wt"),
        });
        services.TryAddScoped<IAgentTaskStore, AgentTaskStore>();
        services.AddScoped<AgentTaskService>();
        services.TryAddScoped<IAgentTaskReplyStore, AgentTaskReplyStore>();
        services.AddSingleton<AgentTaskReplyService>();
        services.AddPhase9DispatcherStore();
        services.AddScoped<AgentTaskDispatcher>();

        configureServices?.Invoke(services);
        var provider = services.BuildServiceProvider();
        return (provider.CreateScope().ServiceProvider.GetRequiredService<AgentTaskDispatcher>(), stopper, provider);
    }

    private static async Task<(Guid AgentId, Guid SessionId)> SeedWarmAgentAsync(
        string directory, AgentModelLevel level, int idleMinutes, Guid? reservedForRoot = null,
        Guid? projectId = null, AgentKind kind = AgentKind.ClaudeCode,
        string? launchEnvJson = null, string? connectionString = null, string? effectiveModelId = null)
    {
        var sessionId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await using var db = CreateContext(connectionString);
        db.AgentSessions.Add(new AgentSession
        {
            Id = sessionId,
            DefinitionName = "fake",
            AgentKind = kind,
            EffectiveModelId = effectiveModelId,
            Status = SessionStatus.Running,
            Cwd = directory,
            Cols = 120,
            Rows = 30,
            CreatedAt = now,
            StartedAt = now,
            LastSeenAt = now,
        });
        db.Agents.Add(new Agent
        {
            Id = agentId,
            Name = $"task-{agentId:N}"[..13],
            Slug = $"task-{agentId:N}"[..13],
            WorkingDirectory = directory,
            Details = "Warm pool delegate.",
            Status = AgentStatus.Idle,
            Kind = kind,
            ModelLevel = level,
            PoolClaudeEffort = ClaudeLaunchArgs.Effort(level),
            IsPoolDelegate = true,
            PoolIdleSince = now.AddMinutes(-idleMinutes),
            PoolReservedForRootTaskId = reservedForRoot,
            PoolProjectId = projectId,
            PersistentSessionId = sessionId.ToString("D"),
            LaunchEnvJson = launchEnvJson ?? "{}",
            CreatedAt = now,
            UpdatedAt = now,
        });
        await db.SaveChangesAsync();
        return (agentId, sessionId);
    }

    private static async Task<Guid> SeedProjectAsync()
    {
        var now = DateTime.UtcNow;
        var project = new Project
        {
            Id = Guid.NewGuid(),
            Name = $"pool-scope-{Guid.NewGuid():N}",
            GitRepositoryUrl = "https://example.test/pool-scope.git",
            BaseBranch = "main",
            CreatedAt = now,
            UpdatedAt = now,
        };
        await using var db = CreateContext();
        db.Projects.Add(project);
        await db.SaveChangesAsync();
        return project.Id;
    }

    private static async Task<AgentTask> SeedQueuedTaskAsync(
        string directory,
        AgentModelLevel level,
        string goal = "do the next piece of work",
        Guid? rootTaskId = null,
        Guid? pinnedAgentId = null,
        Guid? projectId = null,
        AgentKind kind = AgentKind.ClaudeCode,
        string? worktreePath = null,
        string? inheritedLaunchEnvJson = null,
        string? connectionString = null,
        string? requestedModelAlias = null)
    {
        var id = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = id,
            RootTaskId = rootTaskId ?? id,
            Title = goal,
            Goal = goal,
            Role = AgentTaskRole.Docs,
            AgentKind = kind,
            ModelLevel = level,
            RequestedModelAlias = requestedModelAlias,
            Workspace = worktreePath is null ? WorkspaceMode.Shared : WorkspaceMode.Worktree,
            WorkingDirectory = directory,
            WorktreePath = worktreePath,
            ProjectId = projectId,
            AgentId = pinnedAgentId,
            Ephemeral = pinnedAgentId is null,
            Status = AgentTaskStatus.Queued,
            InheritedLaunchEnvJson = inheritedLaunchEnvJson ?? "{}",
            CreatedAt = DateTime.UtcNow,
        };
        await using var db = CreateContext(connectionString);
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        return task;
    }

    /// <summary>A settled task this session already ran — the "previous work" a reuse compacts away.</summary>
    private static async Task<AgentTask> SeedSettledTaskOnAsync(
        Guid agentId, Guid sessionId, string directory, string? tokenHash, string? connectionString = null)
    {
        var id = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = id,
            RootTaskId = id,
            Title = "the previous work",
            Goal = "the previous work",
            Role = AgentTaskRole.Docs,
            ModelLevel = AgentModelLevel.Medium,
            Workspace = WorkspaceMode.Shared,
            WorkingDirectory = directory,
            AgentId = agentId,
            AgentSessionId = sessionId,
            Status = AgentTaskStatus.Succeeded,
            TokenHash = tokenHash,
            CreatedAt = DateTime.UtcNow.AddMinutes(-20),
            DispatchedAt = DateTime.UtcNow.AddMinutes(-19),
            CompletedAt = DateTime.UtcNow.AddMinutes(-10),
        };
        await using var db = CreateContext(connectionString);
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        return task;
    }

    private static async Task MarkReservedAsync(Guid agentId, Guid rootTaskId)
    {
        await using var db = CreateContext();
        var agent = await db.Agents.SingleAsync(a => a.Id == agentId);
        agent.PoolReservedForRootTaskId = rootTaskId;
        await db.SaveChangesAsync();
    }

    private static async Task<(Guid AgentId, Guid SessionId, Guid TaskId)> SeedDispatchedPoolTaskAsync(
        string directory, WorkspaceMode workspace, string? worktreePath, int dispatchedMinutesAgo = 11)
    {
        var sessionId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var agentName = $"task-{agentId:N}"[..13];
        await using var db = CreateContext();
        db.AgentSessions.Add(new AgentSession
        {
            Id = sessionId,
            DefinitionName = "fake",
            AgentKind = AgentKind.ClaudeCode,
            Status = SessionStatus.Running,
            Cwd = worktreePath ?? directory,
            Cols = 120,
            Rows = 30,
            CreatedAt = now,
            StartedAt = now,
            LastSeenAt = now,
        });
        db.Agents.Add(new Agent
        {
            Id = agentId,
            Name = agentName,
            Slug = agentName,
            WorkingDirectory = worktreePath ?? directory,
            Details = "CARD-0221 recovery test delegate.",
            PoolClaudeEffort = "medium",
            Status = AgentStatus.Running,
            Kind = AgentKind.ClaudeCode,
            ModelLevel = AgentModelLevel.Medium,
            IsPoolDelegate = true,
            PersistentSessionId = sessionId.ToString("D"),
            CreatedAt = now,
            UpdatedAt = now,
        });
        db.AgentTasks.Add(new AgentTask
        {
            Id = taskId,
            RootTaskId = taskId,
            Title = "CARD-0221 recovered worktree",
            Goal = "Do the thing.",
            Role = AgentTaskRole.Docs,
            AgentKind = AgentKind.ClaudeCode,
            ModelLevel = AgentModelLevel.Medium,
            Workspace = workspace,
            WorkingDirectory = directory,
            WorktreePath = worktreePath,
            AgentId = agentId,
            AgentName = agentName,
            AgentSessionId = sessionId,
            Status = AgentTaskStatus.Dispatched,
            CreatedAt = now.AddMinutes(-dispatchedMinutesAgo),
            DispatchedAt = now.AddMinutes(-dispatchedMinutesAgo),
        });
        await db.SaveChangesAsync();
        return (agentId, sessionId, taskId);
    }

    private static async Task<(Guid AgentId, Guid SessionId)> SeedRecoveredWorktreeDelegateAsync(
        string worktreePath, int idleMinutes, bool withIncident)
    {
        Directory.CreateDirectory(worktreePath);
        var sessionId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var agentName = $"task-{agentId:N}"[..13];
        await using var db = CreateContext();
        db.AgentSessions.Add(new AgentSession
        {
            Id = sessionId,
            DefinitionName = "fake",
            AgentKind = AgentKind.ClaudeCode,
            Status = SessionStatus.Running,
            Cwd = worktreePath,
            Cols = 120,
            Rows = 30,
            CreatedAt = now,
            StartedAt = now,
            LastSeenAt = now,
        });
        db.Agents.Add(new Agent
        {
            Id = agentId,
            Name = agentName,
            Slug = agentName,
            WorkingDirectory = worktreePath,
            Details = "CARD-0221 recovered worktree delegate.",
            PoolClaudeEffort = "medium",
            Status = AgentStatus.Idle,
            Kind = AgentKind.ClaudeCode,
            ModelLevel = AgentModelLevel.Medium,
            IsPoolDelegate = true,
            PoolIdleSince = now.AddMinutes(-idleMinutes),
            PoolReservedForRootTaskId = null,
            PersistentSessionId = sessionId.ToString("D"),
            CreatedAt = now,
            UpdatedAt = now,
        });
        var taskId = Guid.NewGuid();
        db.AgentTasks.Add(new AgentTask
        {
            Id = taskId,
            RootTaskId = taskId,
            Title = "recovered worktree",
            Goal = "recovered worktree",
            Role = AgentTaskRole.Docs,
            ModelLevel = AgentModelLevel.Medium,
            Workspace = WorkspaceMode.Worktree,
            WorkingDirectory = worktreePath,
            WorktreePath = worktreePath,
            AgentId = agentId,
            AgentSessionId = sessionId,
            Status = AgentTaskStatus.Succeeded,
            CompletedAt = now.AddMinutes(-idleMinutes),
            RecoveredAt = now.AddMinutes(-idleMinutes),
            CreatedAt = now.AddMinutes(-idleMinutes - 10),
            DispatchedAt = now.AddMinutes(-idleMinutes - 10),
        });
        if (withIncident)
        {
            db.AgentIncidents.Add(new AgentIncident
            {
                Id = Guid.NewGuid(),
                AgentId = agentId,
                SessionId = sessionId,
                Kind = AgentIncidentKind.DelegateBindRefusalRecovered,
                Severity = AlertSeverity.Warning,
                Message = "recovered from an unbound session",
                CreatedAt = now.AddMinutes(-idleMinutes),
            });
        }

        await db.SaveChangesAsync();
        return (agentId, sessionId);
    }

    private static async Task<(Guid AgentId, Guid SessionId)> SeedStalePoolDelegateAsync(
        string directory, bool withIncident)
    {
        var sessionId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var agentName = $"task-{agentId:N}"[..13];
        await using var db = CreateContext();
        db.AgentSessions.Add(new AgentSession
        {
            Id = sessionId,
            DefinitionName = "fake",
            AgentKind = AgentKind.ClaudeCode,
            Status = SessionStatus.Stopped,
            Cwd = directory,
            Cols = 120,
            Rows = 30,
            CreatedAt = now.AddDays(-8),
            StartedAt = now.AddDays(-8),
            EndedAt = now.AddDays(-8),
            LastSeenAt = now.AddDays(-8),
        });
        db.Agents.Add(new Agent
        {
            Id = agentId,
            Name = agentName,
            Slug = agentName,
            WorkingDirectory = directory,
            Details = "CARD-0221 stale pool row.",
            Status = AgentStatus.Running,
            Kind = AgentKind.ClaudeCode,
            ModelLevel = AgentModelLevel.Medium,
            IsPoolDelegate = true,
            PoolIdleSince = null,
            PersistentSessionId = sessionId.ToString("D"),
            CreatedAt = now.AddDays(-8),
            UpdatedAt = now.AddDays(-8),
        });
        db.AgentTasks.Add(new AgentTask
        {
            Id = Guid.NewGuid(),
            RootTaskId = Guid.NewGuid(),
            Title = "stale recovered",
            Goal = "stale recovered",
            Role = AgentTaskRole.Docs,
            ModelLevel = AgentModelLevel.Medium,
            Workspace = WorkspaceMode.Worktree,
            WorkingDirectory = directory,
            AgentId = agentId,
            AgentSessionId = sessionId,
            Status = AgentTaskStatus.Succeeded,
            CompletedAt = now.AddDays(-8),
            RecoveredAt = now.AddDays(-8),
            CreatedAt = now.AddDays(-8),
            DispatchedAt = now.AddDays(-8),
        });
        if (withIncident)
        {
            db.AgentIncidents.Add(new AgentIncident
            {
                Id = Guid.NewGuid(),
                AgentId = agentId,
                SessionId = sessionId,
                Kind = AgentIncidentKind.DelegateBindRefusalRecovered,
                Severity = AlertSeverity.Warning,
                Message = "stale recovered row",
                CreatedAt = now.AddDays(-8),
            });
        }

        await db.SaveChangesAsync();
        return (agentId, sessionId);
    }

    private static async Task<(Guid AgentId, Guid SessionId, string AgentName, AgentTask Blocked, AgentTask FollowUp)>
        SeedFollowUpBehindBlockedAsync(string directory, string connectionString)
    {
        var (agentId, sessionId) = await SeedWarmAgentAsync(
            directory, AgentModelLevel.Medium, idleMinutes: 0, connectionString: connectionString);
        string agentName;
        AgentTask blocked;
        await using (var db = CreateContext(connectionString))
        {
            var agent = await db.Agents.SingleAsync(a => a.Id == agentId);
            agent.Status = AgentStatus.Running;
            agent.PoolIdleSince = null;
            agentName = agent.Name;
            var now = DateTime.UtcNow;
            var blockedId = Guid.NewGuid();
            blocked = new AgentTask
            {
                Id = blockedId,
                RootTaskId = blockedId,
                Title = "blocked occupant",
                Goal = "blocked occupant",
                Role = AgentTaskRole.Docs,
                AgentKind = AgentKind.ClaudeCode,
                ModelLevel = AgentModelLevel.Medium,
                Workspace = WorkspaceMode.Shared,
                WorkingDirectory = directory,
                AgentId = agentId,
                AgentSessionId = sessionId,
                Status = AgentTaskStatus.Blocked,
                DispatchedAt = now.AddMinutes(-5),
                CompletedAt = now.AddMinutes(-1),
                CreatedAt = now.AddMinutes(-6),
            };
            db.AgentTasks.Add(blocked);
            await db.SaveChangesAsync();
        }

        var followUp = await SeedQueuedTaskAsync(
            directory, AgentModelLevel.Medium, pinnedAgentId: agentId, connectionString: connectionString);
        return (agentId, sessionId, agentName, blocked, followUp);
    }

    private static Task<List<AgentTaskEvent>> HeldAsync(AppDbContext db, Guid taskId) =>
        db.AgentTaskEvents.AsNoTracking()
            .Where(e => e.AgentTaskId == taskId && e.Type == AgentTaskEventType.Held)
            .OrderBy(e => e.At).ThenBy(e => e.Id)
            .ToListAsync();

    private static Task<List<AgentTaskEvent>> AgedAsync(AppDbContext db, Guid taskId) =>
        db.AgentTaskEvents.AsNoTracking()
            .Where(e => e.AgentTaskId == taskId && e.Type == AgentTaskEventType.HeldAged)
            .OrderBy(e => e.At).ThenBy(e => e.Id)
            .ToListAsync();

    private static DateTime UtcMs()
    {
        var now = DateTime.UtcNow;
        return now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMillisecond));
    }

    private static async Task<(Guid AgentId, Guid SessionId, string AgentName, AgentTask Occupant, string Hash)>
        SeedSettledStandingAsync(string directory, string connectionString)
    {
        var (agentId, sessionId) = await SeedWarmAgentAsync(
            directory, AgentModelLevel.Medium, idleMinutes: 0, connectionString: connectionString);
        var (_, hash) = AgentTaskService.NewToken();
        AgentTask occupant;
        string agentName;
        await using (var db = CreateContext(connectionString))
        {
            var agent = await db.Agents.SingleAsync(a => a.Id == agentId);
            agent.IsPoolDelegate = false;
            agent.AlwaysOn = true;
            agent.Status = AgentStatus.Running;
            agent.PoolIdleSince = null;
            agentName = agent.Name;
            occupant = new AgentTask
            {
                Id = Guid.NewGuid(),
                Title = "standing occupant",
                Goal = "standing occupant",
                Role = AgentTaskRole.Docs,
                AgentKind = AgentKind.ClaudeCode,
                ModelLevel = AgentModelLevel.Medium,
                Workspace = WorkspaceMode.ReadOnly,
                WorkingDirectory = directory,
                AgentId = agentId,
                AgentSessionId = sessionId,
                Status = AgentTaskStatus.Succeeded,
                TokenHash = hash,
                DispatchedAt = DateTime.UtcNow.AddMinutes(-5),
                CompletedAt = DateTime.UtcNow.AddMinutes(-1),
                CreatedAt = DateTime.UtcNow.AddMinutes(-6),
            };
            occupant.RootTaskId = occupant.Id;
            db.AgentTasks.Add(occupant);
            await db.SaveChangesAsync();
        }

        return (agentId, sessionId, agentName, occupant, hash);
    }

    private static async Task<AgentTask> SeedStandingFollowUpAsync(
        string directory, Guid agentId, string connectionString, AgentTaskRole role)
    {
        var followUp = await SeedQueuedTaskAsync(
            directory, AgentModelLevel.Medium, pinnedAgentId: agentId, connectionString: connectionString);
        await using var db = CreateContext(connectionString);
        var row = await db.AgentTasks.SingleAsync(t => t.Id == followUp.Id);
        row.Role = role;
        row.SpecialistInputPolicyJson = null;
        await db.SaveChangesAsync();
        followUp.Role = role;
        return followUp;
    }

    private static async Task WaitForPlacementOverlapAsync(
        string connectionString, int holderPid, Task left, Task right, CancellationToken ct)
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (DateTime.UtcNow < until)
        {
            ct.ThrowIfCancellationRequested();
            if (left.IsCompleted && right.IsCompleted)
                throw new InvalidOperationException(
                    "both placers finished before the session lock overlap: "
                    + await CapacityLockProbe.DescribeAsync(left) + " | "
                    + await CapacityLockProbe.DescribeAsync(right));
            var (sessionWaiters, chained) = await CountPlacementOverlapAsync(connectionString, holderPid, ct);
            if (sessionWaiters >= 2 || (sessionWaiters >= 1 && chained >= 1))
                return;
            await Task.Delay(20, ct);
        }

        throw new TimeoutException("the two standing placers did not overlap inside the session lock");
    }

    private static async Task<(int SessionWaiters, int Chained)> CountPlacementOverlapAsync(
        string connectionString, int holderPid, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(
            """
            WITH waits AS (
                SELECT pid, pg_blocking_pids(pid) AS blockers
                FROM pg_stat_activity
                WHERE datname = current_database()
                  AND pid <> pg_backend_pid()
                  AND wait_event_type = 'Lock'
            )
            SELECT
                (SELECT count(*) FROM waits WHERE @holder = ANY (blockers))::int,
                (SELECT count(*) FROM waits follower
                  WHERE NOT (@holder = ANY (follower.blockers))
                    AND EXISTS (
                        SELECT 1 FROM waits leader
                        WHERE @holder = ANY (leader.blockers)
                          AND leader.pid = ANY (follower.blockers)))::int
            """, connection);
        command.Parameters.AddWithValue("holder", holderPid);
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return (reader.GetInt32(0), reader.GetInt32(1));
    }

    private static AppDbContext CreateContext(string? connectionString = null) =>
        new(TestDbFixture.CreateDbContextOptions(connectionString ?? CaseDatabase.ConnectionString));

    private static AgentService CreateAgentService(AppDbContext db) => new(
        new AgentStore(db),
        new EfUnitOfWork(db),
        new HerdrLaneStore(db),
        new CardWorkflowRunFactory(TimeProvider.System),
        new MockEventBus(),
        TimeProvider.System,
        new NoOpDirectoryWriter(),
        NullLogger<AgentService>.Instance);

    private sealed class NoOpDirectoryWriter : IDirectoryWriter
    {
        public void CreateDirectory(string path) { }
    }

    private sealed class TempWorkspace : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("antiphon-pool-test").FullName;

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch (IOException) { }
        }
    }

    /// <summary>
    /// CARD-0222: an OFFSET over the real clock, not a frozen instant. The janitor cutoff is
    /// <c>UtcNow - PoolIdleRetireMinutes</c>; advancing the offset is how a test crosses the TTL
    /// without wedging any <c>Task.Delay(..., timeProvider)</c> poll loop in the same graph.
    /// </summary>
    private sealed class OffsetTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private TimeSpan _offset = start - DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + _offset;

        public void Advance(TimeSpan by) => _offset += by;
    }
}
