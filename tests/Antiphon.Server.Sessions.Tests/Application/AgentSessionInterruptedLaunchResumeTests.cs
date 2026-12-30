using Antiphon.Agents.Pty;
using System.Text;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0340 S1: an interrupted Starting launch is resumed on the existing runner session for
/// delegate work, and failed loudly (kill + reason) when extras are not durable.
/// </summary>
[Category("Integration")]
[NotInParallel("AgentSessionInterruptedLaunchResume")]
public class AgentSessionInterruptedLaunchResumeTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Interrupted_Grok_start_recovers_committed_runner_receipt_once_before_work(bool missingReceipt)
    {
        var adapter = new FakeAgentProtocolAdapter { ReadyResult = true };
        var runner = new RecordingKillRunner();
        await using var fixture = await ResumeFixture.CreateAsync(adapter, runner, dispatchedTask: true);
        adapter.RegisterOnStart = fixture.Runtime;
        await using var db = ResumeFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        var content = "committed runner rules\r\nretained tail café";
        var receipt = await new Antiphon.SessionRunner.GrokRulesFileStore(Path.Combine(session.Cwd, "runner"), new())
            .WriteAsync(session.Id, new(content, 1, Guid.NewGuid()), CancellationToken.None);
        runner.Receipt = missingReceipt ? null : receipt;
        session.AgentKind = AgentKind.Grok;
        session.GrokRulesGeneration = receipt.Generation;
        session.GrokRulesExpectedSha256 = receipt.Sha256;
        session.GrokRulesExpectedByteCount = receipt.ByteCount;
        session.GrokRulesState = GrokRulesState.Pending;
        session.GrokRulesReceiptJson = null; // crash after runner commit, before server receipt commit
        (await db.AgentTasks.SingleAsync(t => t.Id == fixture.TaskId)).AgentKind = AgentKind.Grok;
        await db.SaveChangesAsync();
        var work = await fixture.SeedPendingBriefAsync();
        adapter.OnSubmitted = async body =>
        {
            await fixture.InsertTranscriptAsync(TranscriptKinds.UserPrompt, body);
            if (body.StartsWith("[antiphon-grok-rules:", StringComparison.Ordinal))
            {
                await using var observe = ResumeFixture.CreateContext();
                var refresh = await observe.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == session.Id && m.RulesRefreshKey != null);
                await fixture.InsertTranscriptAsync(TranscriptKinds.AssistantText,
                    $"ANTIPHON_RULES_ACK id={refresh.Id:N} generation={receipt.Generation:N} sha256={receipt.Sha256}");
            }
            await fixture.InsertTranscriptAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        };
        if (missingReceipt) await Should.ThrowAsync<Exception>(fixture.ResumeAsync());
        else { await fixture.ResumeAsync(); await fixture.ResumeAsync(); }
        await db.Entry(session).ReloadAsync();
        runner.Starts.ShouldBe(0, "recovery attaches to the committed runner session, never starts a second child");
        (await File.ReadAllBytesAsync(receipt.Path)).ShouldBe(Encoding.UTF8.GetBytes(content));
        if (missingReceipt)
        {
            adapter.SubmittedBodies.ShouldBeEmpty(); adapter.Killed.ShouldBeTrue();
            session.Status.ShouldBe(SessionStatus.Failed);
            (await db.SessionQueuedMessages.SingleAsync(m => m.Id == work)).Status.ShouldBe(QueuedMessageStatus.Pending);
        }
        else
        {
            session.Status.ShouldBe(SessionStatus.Running); session.GrokRulesState.ShouldBe(GrokRulesState.Ready);
            GrokRulesRefreshService.Receipt(session).ShouldBe(receipt);
            var refresh = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == session.Id && m.RulesRefreshKey != null);
            refresh.RulesAcknowledgedAt.ShouldNotBeNull(); refresh.DeliveryAttempts.ShouldBe(1);
            adapter.SubmittedBodies.First().ShouldStartWith(GrokRulesRefreshService.Header(refresh.Id));
            adapter.SubmittedBodies.Last().ShouldContain("Do the thing.");
            runner.Killed.ShouldBeEmpty();
        }
    }

    [Test]
    public async Task Delegate_Starting_row_attaches_becomes_Running_and_flushes_the_pending_brief()
    {
        var adapter = new FakeAgentProtocolAdapter { ReadyResult = true };
        var runner = new RecordingKillRunner();
        await using var fixture = await ResumeFixture.CreateAsync(adapter, runner, dispatchedTask: true);
        adapter.RegisterOnStart = fixture.Runtime;
        adapter.OnSubmitted = async submitted =>
        {
            await fixture.InsertTranscriptAsync(TranscriptKinds.UserPrompt, submitted);
            await fixture.InsertTranscriptAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        };
        var queued = await fixture.SeedPendingBriefAsync();

        await fixture.ResumeAsync();

        adapter.Attached.ShouldBeTrue();
        adapter.Started.ShouldBeTrue("attach, not StartAsync, is what resumed the process");
        await using var db = ResumeFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        session.Status.ShouldBe(SessionStatus.Running);
        session.LaunchResumedAt.ShouldNotBeNull();
        (await db.SessionQueuedMessages.SingleAsync(m => m.Id == queued))
            .Status.ShouldBe(QueuedMessageStatus.Sent);
        (await db.AgentTaskEvents.CountAsync(
            e => e.AgentTaskId == fixture.TaskId && e.Type == AgentTaskEventType.Warning))
            .ShouldBe(1);
        var incident = await db.AgentIncidents.SingleAsync(
            i => i.AgentId == fixture.AgentId && i.Kind == AgentIncidentKind.LaunchInterruptedByRestart);
        incident.Severity.ShouldBe(AlertSeverity.Warning);
        runner.Killed.ShouldBeEmpty();
    }

    [Test]
    public async Task ContendedRestartAttachmentRetainsTheRunnerProcess()
    {
        var waiter = new WorkspaceAdmissionWaitProbe();
        var adapter = new FakeAgentProtocolAdapter { ReadyResult = true };
        var runner = new RecordingKillRunner();
        await using var fixture = await ResumeFixture.CreateAsync(adapter, runner, dispatchedTask: true, waiter);
        adapter.RegisterOnStart = fixture.Runtime;
        adapter.OnSubmitted = async submitted =>
        {
            await fixture.InsertTranscriptAsync(TranscriptKinds.UserPrompt, submitted);
            await fixture.InsertTranscriptAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        };
        var brief = await fixture.SeedPendingBriefAsync();

        await using var db = ResumeFixture.CreateContext();
        var before = await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == fixture.SessionId);
        await using var holder = new Npgsql.NpgsqlConnection(db.Database.GetConnectionString());
        await holder.OpenAsync();
        await using var transaction = await WorkspaceAdmissionWaitProbe.HoldAsync(holder);
        var resume = fixture.ResumeAsync();
        await waiter.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        var stayedPending = await WorkspaceAdmissionWaitProbe.StillWaitingAsync(resume);
        var whileHeld = await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == fixture.SessionId);
        await transaction.RollbackAsync();

        stayedPending.ShouldBeTrue(resume.Exception?.GetBaseException().Message);
        whileHeld.Status.ShouldBe(SessionStatus.Starting);
        whileHeld.StartedAt.ShouldBe(before.StartedAt);
        whileHeld.FailureReason.ShouldBeNull();
        await resume;
        var attached = await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == fixture.SessionId);
        attached.Status.ShouldBe(SessionStatus.Running);
        attached.StartedAt.ShouldBe(before.StartedAt);
        adapter.Attached.ShouldBeTrue();
        adapter.Killed.ShouldBeFalse();
        runner.Killed.ShouldBeEmpty();
        (await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Id == brief))
            .Status.ShouldBe(QueuedMessageStatus.Sent);
    }

    [Test]
    public async Task Ready_false_fails_kills_the_adapter_and_the_agent()
    {
        var adapter = new FakeAgentProtocolAdapter { ReadyResult = false };
        await using var fixture = await ResumeFixture.CreateAsync(adapter, dispatchedTask: true);

        await Should.ThrowAsync<InvalidOperationException>(fixture.ResumeAsync());

        adapter.Attached.ShouldBeTrue();
        adapter.Lifecycle.ShouldBe(["KillGeneration", "Dispose"]);
        await using var db = ResumeFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        adapter.KillGenerationCalls.ShouldBe([SessionGeneration.Normalize(session.StartedAt)]);
        session.Status.ShouldBe(SessionStatus.Failed);
        session.FailureReason.ShouldContain("Resumed launch after a server restart failed");
        session.TerminationSource.ShouldBe(SessionTerminationSource.SystemRequest);
        var agent = await db.Agents.SingleAsync(a => a.Id == fixture.AgentId);
        agent.Status.ShouldBe(AgentStatus.Failed);
        (await db.AgentIncidents.SingleAsync(
            i => i.AgentId == fixture.AgentId && i.Kind == AgentIncidentKind.LaunchInterruptedByRestart))
            .Severity.ShouldBe(AlertSeverity.Error);
    }

    [Test]
    public async Task Sign_in_block_persists_LaunchBlock()
    {
        var grokHome = Path.Combine(Path.GetTempPath(), $"antiphon-grok-home-{Guid.NewGuid():N}");
        var reason = GrokSignInPromptDetector.BlockReason(grokHome);
        var adapter = new FakeAgentProtocolAdapter
        {
            ReadyResult = false,
            LaunchBlock = new AgentLaunchBlock(
                AgentLaunchBlockKind.ProviderSignInRequired, reason, grokHome),
        };
        await using var fixture = await ResumeFixture.CreateAsync(adapter, dispatchedTask: true);

        var ex = await Should.ThrowAsync<AgentLaunchBlockedException>(fixture.ResumeAsync());
        ex.Block.Kind.ShouldBe(AgentLaunchBlockKind.ProviderSignInRequired);

        await using var db = ResumeFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        session.Status.ShouldBe(SessionStatus.Failed);
        session.LaunchBlock.ShouldBe(SessionLaunchBlock.ProviderSignInRequired);
        session.FailureReason.ShouldContain("Resumed launch after a server restart failed");
    }

    [Test]
    public async Task Non_delegate_Starting_row_does_not_attach_and_kills_through_the_runner()
    {
        var adapter = new FakeAgentProtocolAdapter();
        var runner = new RecordingKillRunner();
        await using var fixture = await ResumeFixture.CreateAsync(adapter, runner, dispatchedTask: false);

        await fixture.ResumeAsync();

        adapter.Attached.ShouldBeFalse();
        runner.Killed.ShouldContain(fixture.SessionId);
        await using var db = ResumeFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        session.Status.ShouldBe(SessionStatus.Failed);
        session.FailureReason.ShouldContain("launch notes, remote-control name and initial prompt are not durable");
        session.TerminationSource.ShouldBe(SessionTerminationSource.SystemRequest);
        var agent = await db.Agents.SingleAsync(a => a.Id == fixture.AgentId);
        agent.Status.ShouldBe(AgentStatus.Failed);
    }

    [Test]
    public async Task Already_Running_row_is_a_noop()
    {
        var adapter = new FakeAgentProtocolAdapter();
        var runner = new RecordingKillRunner();
        await using var fixture = await ResumeFixture.CreateAsync(adapter, runner, dispatchedTask: true);
        DateTime startedAt;
        await using (var db = ResumeFixture.CreateContext())
        {
            var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
            session.Status = SessionStatus.Running;
            startedAt = session.StartedAt;
            var taskId = fixture.TaskId!.Value;
            db.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(),
                AgentSessionId = fixture.SessionId,
                Sequence = 1,
                Kind = TranscriptKinds.UserPrompt,
                Uuid = $"receipt-{Guid.NewGuid():N}",
                Role = "user",
                Text = DelegationReportFormatter.TaskMarker(taskId) + "\n\nDo the thing.",
                Timestamp = DateTime.UtcNow,
                CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        runner.AcceptedStartedAt = startedAt;
        await fixture.ResumeAsync();

        adapter.Attached.ShouldBeFalse();
        runner.Killed.ShouldBeEmpty();
        runner.Starts.ShouldBe(0);
        await using var verify = ResumeFixture.CreateContext();
        var row = await verify.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        row.Status.ShouldBe(SessionStatus.Running);
        row.LaunchResumedAt.ShouldBeNull();
        row.StartedAt.ShouldBe(startedAt);
        (await verify.AgentIncidents.CountAsync(
            i => i.SessionId == fixture.SessionId && i.Kind == AgentIncidentKind.LaunchInterruptedByRestart))
            .ShouldBe(0);
        (await verify.SessionQueuedMessages.CountAsync(m => m.AgentSessionId == fixture.SessionId)).ShouldBe(0);
    }

    [Test]
    public async Task Running_delegate_missing_brief_is_recovered_without_a_restart()
    {
        var adapter = new FakeAgentProtocolAdapter();
        var runner = new RecordingKillRunner();
        await using var fixture = await ResumeFixture.CreateAsync(adapter, runner, dispatchedTask: true);
        adapter.RegisterOnStart = fixture.Runtime;
        adapter.OnSubmitted = async body =>
        {
            await using var db = ResumeFixture.CreateContext();
            db.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(),
                AgentSessionId = fixture.SessionId,
                Sequence = 1,
                Kind = TranscriptKinds.UserPrompt,
                Uuid = $"recovered-{Guid.NewGuid():N}",
                Role = "user",
                Text = body,
                Timestamp = DateTime.UtcNow,
                CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        };
        DateTime startedAt;
        await using (var db = ResumeFixture.CreateContext())
        {
            var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
            session.Status = SessionStatus.Running;
            startedAt = session.StartedAt;
            await db.SaveChangesAsync();
        }

        runner.AcceptedStartedAt = startedAt;
        fixture.Runtime.SetTestAcceptedStartedAt(fixture.SessionId, startedAt);
        await fixture.ResumeAsync();

        adapter.Attached.ShouldBeTrue();
        adapter.StartedAcceptedGeneration.ShouldBeNull();
        runner.Starts.ShouldBe(0);
        runner.Killed.ShouldBeEmpty();
        await using var verify = ResumeFixture.CreateContext();
        var row = await verify.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        row.Status.ShouldBe(SessionStatus.Running);
        row.LaunchResumedAt.ShouldBeNull();
        row.StartedAt.ShouldBe(startedAt);
        var briefs = await verify.SessionQueuedMessages
            .Where(m => m.AgentSessionId == fixture.SessionId && m.Origin == QueuedMessageOrigin.Delegation)
            .ToListAsync();
        briefs.Count.ShouldBe(1);
        briefs[0].Status.ShouldBe(QueuedMessageStatus.Sent);
        briefs[0].DeliveryAttempts.ShouldBe(1);
        var marker = DelegationReportFormatter.TaskMarker(fixture.TaskId!.Value);
        var payload = briefs[0].RemoteSpillBody;
        if (string.IsNullOrEmpty(payload))
        {
            var spillPath = DispatchBriefEvidence.AbsoluteSpillPath(briefs[0].Body);
            payload = spillPath is not null && File.Exists(spillPath)
                ? File.ReadAllText(spillPath)
                : briefs[0].Body;
        }

        payload.Contains("Do the thing.", StringComparison.Ordinal).ShouldBeTrue();
        payload.Contains(marker, StringComparison.Ordinal).ShouldBeTrue();
        briefs[0].Body.Contains(marker, StringComparison.Ordinal).ShouldBeTrue();
        (await verify.AgentIncidents.CountAsync(
            i => i.SessionId == fixture.SessionId && i.Kind == AgentIncidentKind.LaunchInterruptedByRestart))
            .ShouldBe(0);
        var prompts = await verify.TranscriptEntries
            .Where(t => t.AgentSessionId == fixture.SessionId && t.Kind == TranscriptKinds.UserPrompt)
            .Select(t => t.Text)
            .ToListAsync();
        prompts.Count.ShouldBe(1);
        prompts[0]!.Contains(marker, StringComparison.Ordinal).ShouldBeTrue();
        PromptSubmissionMatch.IsCompleteIn(briefs[0].Body, prompts[0]).ShouldBeTrue();
    }

    [Test]
    public async Task Adapter_without_attach_takes_the_not_resumable_arm()
    {
        var adapter = new NonAttachableAdapter();
        var runner = new RecordingKillRunner();
        await using var fixture = await ResumeFixture.CreateAsync(adapter, runner, dispatchedTask: true);

        await fixture.ResumeAsync();

        runner.Killed.ShouldContain(fixture.SessionId);
        await using var db = ResumeFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        session.Status.ShouldBe(SessionStatus.Failed);
        session.FailureReason.ShouldContain("not durable");
    }

    /// <summary>
    /// GitHub #74 (CARD-2198): the not-resumable arm kills by session id, so it first reads the runner's accepted
    /// generation and spares only a NEWER one (a later launch of the same id). Equal, older, absent or unreadable
    /// evidence kills and fails as before.
    /// </summary>
    [Test]
    [Arguments("newer")]
    [Arguments("equal")]
    [Arguments("older")]
    [Arguments("none")]
    [Arguments("unreadable")]
    public async Task Gh74_not_resumable_arm_spares_only_a_newer_runner_generation(string generation)
    {
        var adapter = new FakeAgentProtocolAdapter();
        var runner = new RecordingKillRunner();
        await using var fixture = await ResumeFixture.CreateAsync(adapter, runner, dispatchedTask: false);
        await ArmRunnerGenerationAsync(fixture, runner, generation);

        await fixture.ResumeAsync();

        adapter.Attached.ShouldBeFalse();
        await using var db = ResumeFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        if (generation == "newer")
        {
            runner.Killed.ShouldBeEmpty("a newer live generation of the same session id is not this launch's to kill");
            session.Status.ShouldBe(SessionStatus.Starting);
            session.FailureReason.ShouldBeNull();
            (await db.AgentIncidents.CountAsync(
                i => i.SessionId == fixture.SessionId && i.Kind == AgentIncidentKind.LaunchInterruptedByRestart)).ShouldBe(0);
        }
        else
        {
            runner.Killed.ShouldContain(fixture.SessionId, $"{generation} runner evidence kills as before");
            session.Status.ShouldBe(SessionStatus.Failed);
            session.FailureReason.ShouldContain("not durable");
        }
    }

    /// <summary>
    /// GitHub #74 (CARD-2198): a resume that fails before attach kills by session id in its cleanup; the same
    /// generation read spares only a newer runner generation. The row is failed either way.
    /// </summary>
    [Test]
    [Arguments("newer")]
    [Arguments("equal")]
    [Arguments("older")]
    [Arguments("none")]
    [Arguments("unreadable")]
    public async Task Gh74_failed_resume_before_attach_spares_only_a_newer_runner_generation(string generation)
    {
        var adapter = new FakeAgentProtocolAdapter { AttachResult = false };
        var runner = new RecordingKillRunner();
        await using var fixture = await ResumeFixture.CreateAsync(adapter, runner, dispatchedTask: true);
        await ArmRunnerGenerationAsync(fixture, runner, generation);

        await Should.ThrowAsync<InvalidOperationException>(fixture.ResumeAsync());

        adapter.Attached.ShouldBeFalse();
        if (generation == "newer")
            runner.Killed.ShouldBeEmpty("the failure cleanup must not take down a newer live generation");
        else
            runner.Killed.ShouldContain(fixture.SessionId, $"{generation} runner evidence kills as before");
        await using var db = ResumeFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        session.Status.ShouldBe(SessionStatus.Failed);
        session.FailureReason.ShouldContain("Resumed launch after a server restart failed");
    }

    private static async Task ArmRunnerGenerationAsync(ResumeFixture fixture, RecordingKillRunner runner, string generation)
    {
        await using var db = ResumeFixture.CreateContext();
        var startedAt = (await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == fixture.SessionId)).StartedAt;
        switch (generation)
        {
            case "newer": runner.AcceptedStartedAt = startedAt.AddSeconds(30); break;
            case "equal": runner.AcceptedStartedAt = startedAt; break;
            case "older": runner.AcceptedStartedAt = startedAt.AddSeconds(-30); break;
            case "unreadable": runner.GetFailure = new HttpRequestException("runner unreachable"); break;
            case "none": break;
            default: throw new ArgumentOutOfRangeException(nameof(generation), generation, null);
        }
    }

    private sealed class ResumeFixture : IAsyncDisposable
    {
        public required BridgeQueueHarness Harness { private get; init; }
        public required IServiceScope LaunchScope { private get; init; }
        public required Guid SessionId { get; init; }
        public required Guid AgentId { get; init; }
        public required Guid? TaskId { get; init; }
        public AgentSessionRuntime Runtime => Harness.Runtime;
        public IServiceProvider Services => LaunchScope.ServiceProvider;

        public static AppDbContext CreateContext() => BridgeQueueHarness.CreateContext();

        public static Task<ResumeFixture> CreateAsync(
            IAgentProtocolAdapter adapter,
            bool dispatchedTask) =>
            CreateAsync(adapter, runner: null, dispatchedTask);

        public static async Task<ResumeFixture> CreateAsync(
            IAgentProtocolAdapter adapter,
            RecordingKillRunner? runner,
            bool dispatchedTask, WorkspaceAdmissionWaitProbe? waiter = null)
        {
            var harness = await ClaudeDialogFixture.CreateBridgeAsync(new BridgeQueueHarness.HarnessOptions
            {
                AlwaysOn = false,
                ConfigureDbContext = waiter is null ? null : db => db.AddInterceptors(waiter),
                ConfigureServices = s =>
                {
                    s.AddSingleton(Options.Create(new GrokRulesSettings()));
                    s.AddSingleton<GrokRulesRefreshService>();
                    s.AddSingleton<IAgentProtocolAdapterFactory>(new OneAdapterFactory(
                        adapter is FakeAgentProtocolAdapter fake ? fake.WithClaudeDialogObservation() : adapter));
                    if (runner is not null)
                        s.AddSingleton<ISessionRunnerClient>(runner);
                    if (waiter is not null)
                    {
                        s.AddScoped<IWorkspaceReservationJournal, WorkspaceReservationJournal>();
                        s.AddScoped<WorkspaceUseAdmission>();
                        s.AddScoped<IWorkspaceUseAdmissionStore, WorkspaceUseAdmissionStore>();
                        s.AddSingleton(Options.Create(new WorkspaceAdmissionSettings { LockTimeoutMilliseconds = 100 }));
                    }
                },
            });

            var workspace = Path.Combine(harness.TempRoot, "resume-workspace");
            Directory.CreateDirectory(workspace);
            var sessionId = Guid.NewGuid();
            var now = DateTime.UtcNow;
            Guid? taskId = null;
            await using (var db = CreateContext())
            {
                db.AgentSessions.Add(new AgentSession
                {
                    Id = sessionId,
                    CardId = null,
                    DefinitionName = "fake",
                    AgentKind = AgentKind.ClaudeCode,
                    Status = SessionStatus.Starting,
                    Cwd = workspace,
                    Cols = 120,
                    Rows = 30,
                    CreatedAt = now.AddMinutes(-2),
                    StartedAt = now.AddMinutes(-2),
                    LastSeenAt = now.AddMinutes(-2),
                });
                await db.SaveChangesAsync();
                await db.Agents.Where(a => a.Id == harness.AgentId).ExecuteUpdateAsync(u => u
                    .SetProperty(a => a.Status, AgentStatus.Running)
                    .SetProperty(a => a.PersistentSessionId, sessionId.ToString("D")));

                if (dispatchedTask)
                {
                    taskId = Guid.NewGuid();
                    db.AgentTasks.Add(new AgentTask
                    {
                        Id = taskId.Value,
                        RootTaskId = taskId.Value,
                        Title = "interrupted launch resume",
                        Goal = "Do the thing.",
                        Role = AgentTaskRole.Plan,
                        AgentKind = AgentKind.ClaudeCode,
                        ModelLevel = AgentModelLevel.Frontier,
                        Workspace = WorkspaceMode.Shared,
                        WorkingDirectory = workspace,
                        AgentSessionId = sessionId,
                        AgentId = harness.AgentId,
                        Status = AgentTaskStatus.Dispatched,
                        CreatedAt = now.AddMinutes(-2),
                        DispatchedAt = now.AddMinutes(-2),
                    });
                    await db.SaveChangesAsync();
                }
            }

            if (adapter is FakeAgentProtocolAdapter fakeAdapter)
                await fakeAdapter.EnableClaudeDialogObservationAsync(harness.ConnectionString, sessionId);
            if (runner is not null)
                runner.SessionId = sessionId;

            return new ResumeFixture
            {
                Harness = harness,
                LaunchScope = harness.Provider.CreateScope(),
                SessionId = sessionId,
                AgentId = harness.AgentId,
                TaskId = taskId,
            };
        }

        public Task ResumeAsync() =>
            Services.GetRequiredService<AgentSessionService>()
                .ResumeInterruptedLaunchAsync(SessionId, AgentId, CancellationToken.None);

        public async Task<Guid> SeedPendingBriefAsync()
        {
            var marker = TaskId is Guid id
                ? DelegationReportFormatter.TaskMarker(id) + "\n\nDo the thing."
                : "queued while Starting";
            var queued = await Harness.SeedPendingMessageAsync(marker, SessionId,
                origin: TaskId is null ? QueuedMessageOrigin.Ui : QueuedMessageOrigin.Delegation);
            if (TaskId is Guid taskId)
            {
                await using var db = CreateContext();
                await db.SessionQueuedMessages.Where(m => m.Id == queued).ExecuteUpdateAsync(s => s
                    .SetProperty(m => m.ExecutionTaskId, taskId)
                    .SetProperty(m => m.SourceTaskId, taskId));
            }
            return queued;
        }

        public Task InsertTranscriptAsync(string kind, string? text = null, string? stopReason = null) =>
            Harness.InsertTranscriptEntryAsync(kind, text, stopReason, SessionId);

        public async ValueTask DisposeAsync()
        {
            await using (var db = CreateContext())
            {
                var taskIds = await db.AgentTasks
                    .Where(t => t.AgentSessionId == SessionId)
                    .Select(t => t.Id)
                    .ToListAsync();
                if (taskIds.Count > 0)
                    await db.AgentTaskEvents.Where(e => taskIds.Contains(e.AgentTaskId)).ExecuteDeleteAsync();
                await db.AgentTasks.Where(t => t.AgentSessionId == SessionId).ExecuteDeleteAsync();
                await db.SessionQueuedMessages.Where(m => m.AgentSessionId == SessionId).ExecuteDeleteAsync();
                await db.TranscriptEntries.Where(t => t.AgentSessionId == SessionId).ExecuteDeleteAsync();
                await db.AgentIncidents.Where(i => i.SessionId == SessionId).ExecuteDeleteAsync();
                await db.Alerts.Where(a => a.SessionId == SessionId).ExecuteDeleteAsync();
                await db.AgentSessions.Where(s => s.Id == SessionId).ExecuteDeleteAsync();
            }

            LaunchScope.Dispose();
            await Harness.DisposeAsync();
        }
    }

    private sealed class OneAdapterFactory(IAgentProtocolAdapter adapter) : IAgentProtocolAdapterFactory
    {
        public IAgentProtocolAdapter Create(AgentKind kind) => adapter;
    }

    private sealed class RecordingKillRunner : ISessionRunnerClient
    {
        public GrokRulesReceipt? Receipt { get; set; }
        public DateTime? AcceptedStartedAt { get; set; }
        public int Starts { get; private set; }
        public Guid SessionId { get; set; }
        public List<Guid> Killed { get; } = [];

        public Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SessionRunnerSessionDto>>([Running()]);

        public Exception? GetFailure { get; set; }

        public Task<SessionRunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct) =>
            GetFailure is { } failure
                ? Task.FromException<SessionRunnerSessionDto>(failure)
                : Task.FromResult(Running() with { SessionId = sessionId });

        public Task<SessionRunnerSessionDto> KillAsync(Guid sessionId, CancellationToken ct)
        {
            Killed.Add(sessionId);
            return Task.FromResult(Running() with { SessionId = sessionId, Status = "Exited", ExitCode = 0 });
        }

        public Task<SessionRunnerSessionDto> StartAsync(Guid sessionId, AgentLaunchSpec spec, CancellationToken ct)
        { Starts++; throw new NotSupportedException(); }
        public Task<SessionRunnerBufferDto> GetBufferAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(new SessionRunnerBufferDto(sessionId, "", 0));
        public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(new SessionRunnerSnapshotDto(sessionId, "", "", 0, DateTime.UtcNow));
        public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(new SessionRunnerTranscriptDto(sessionId, [], 0, AcceptedStartedAt: AcceptedStartedAt));
        public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct) => Task.CompletedTask;
        public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) => Task.CompletedTask;
        public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) => Task.CompletedTask;
        public async IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            yield break;
        }

        private SessionRunnerSessionDto Running() =>
            new(SessionId, Pid: 4242, StartedAt: DateTime.UtcNow.AddMinutes(-2),
                Status: "Running", ExitCode: null, ExitReason: AgentExitReason.Unknown, LastSequence: 1,
                GrokRulesReceipt: Receipt, AcceptedStartedAt: AcceptedStartedAt);

        public Task<RunnerKillGenerationResult> KillGenerationAsync(Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct) =>
            Task.FromResult(new RunnerKillGenerationResult(sessionId, false, KillGenerationOutcomes.Missing, null));

        public Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(Guid sessionId, Guid taskId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RunnerTaskConversation>>([]);

        public Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct) =>
            Task.FromResult<RunnerTranscriptRangePage?>(null);

        public Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(HerdrPlacementCheckRequest request, CancellationToken ct) =>
            Task.FromResult(new HerdrPlacementCheckResult("create"));
    }

    private sealed class NonAttachableAdapter : IAgentProtocolAdapter
    {
        public Task<int> Exited => Task.FromResult(0);
        public int? Pid => 1;
        public AgentExitReason ExitReason => AgentExitReason.Unknown;
        public string? AuditDirectory => null;
        public event Action<string>? OnTextDelta { add { } remove { } }
        public Task StartAsync(AgentLaunchSpec spec, CancellationToken ct) => Task.CompletedTask;
        public Task<bool> KillAsync(TimeSpan timeout, CancellationToken ct) => Task.FromResult(true);
        public Task SendPromptAsync(string prompt, CancellationToken ct) => Task.CompletedTask;
        public Task<bool> WaitForFirstPromptOutputAsync(TimeSpan timeout, CancellationToken ct) =>
            Task.FromResult(true);
        public Task SendInputAsync(string input, CancellationToken ct) => Task.CompletedTask;
        public Task ResizeAsync(int cols, int rows, CancellationToken ct) => Task.CompletedTask;
        public Task<bool> WaitForReadyAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<AgentTurnResult> WaitForTurnCompleteAsync(CancellationToken ct) =>
            Task.FromResult(new AgentTurnResult(true, null, false, ""));
        public string SnapshotRawOutput() => "";
        public Task<string> SnapshotRawOutputAsync(CancellationToken ct) => Task.FromResult("");
        public string SnapshotRenderedScreen() => "";
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
