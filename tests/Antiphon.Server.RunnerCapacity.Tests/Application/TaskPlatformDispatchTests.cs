using Microsoft.Extensions.DependencyInjection.Extensions;
using Antiphon.Server.Composition;
using System.Net.WebSockets;
using System.Text.Json;
using Antiphon.Messaging;
using Antiphon.Messaging.Client.Testing;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Files;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0710 V-5. A frozen requirement is checked again before launch and before reused input.
/// A downgraded runner is not retried through the legacy launch operation.
/// </summary>
[Category("Integration")]
public sealed class TaskPlatformDispatchTests
{
    [Test]
    public async Task Outbound_conversion_uses_the_normal_worker_dispatch_without_source_privileges()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        var now = DateTime.UtcNow;
        var projectId = Guid.NewGuid();
        var boardId = Guid.NewGuid();
        var inboundId = Guid.NewGuid();
        var converterId = Guid.NewGuid();
        var channelId = Guid.NewGuid();
        var deliveryId = Guid.NewGuid();
        var sourceTaskId = Guid.NewGuid();
        const string sourceSentinel = "SOURCE_ONLY_DISPATCH_SENTINEL";
        var store = new ChannelOutboundFileStore(Path.Combine(workspace.Path, "outbound"));
        var snapshot = await store.StageAsync(deliveryId, new ChannelReply
        {
            Channel = "fake", ConversationId = channelId.ToString("N"), Text = "frozen",
        }, CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "convert.md"), "Convert locally.");
        var settings = Options.Create(new ChannelOutboundSettings
        {
            Profiles = new Dictionary<string, ChannelOutboundProfile>
            {
                ["convert"] = new() { ProjectId = projectId, AgentId = converterId,
                    PromptFile = "convert.md", Trigger = ChannelOutboundTrigger.EveryAgentReply },
            },
        });
        await using (var seed = new AppDbContext(options))
        {
            seed.Projects.Add(new Project { Id = projectId, Name = "purpose-" + projectId.ToString("N"),
                CreatedAt = now, UpdatedAt = now });
            seed.Boards.Add(new Board { Id = boardId, ProjectId = projectId, Name = "purpose",
                CreatedAt = now, UpdatedAt = now });
            seed.Agents.AddRange(
                new Agent { Id = inboundId, BoardId = boardId, Name = "inbound",
                    Slug = "inbound-" + inboundId.ToString("N"), WorkingDirectory = workspace.Path,
                    LaunchEnvJson = "{\"SOURCE_ONLY\":\"" + sourceSentinel + "\"}" },
                new Agent { Id = converterId, BoardId = boardId, Name = "converter",
                    Slug = "converter-" + converterId.ToString("N"), WorkingDirectory = workspace.Path,
                    Kind = AgentKind.ClaudeCode, ModelLevel = AgentModelLevel.Medium });
            seed.ChatChannels.Add(new ChatChannel { Id = channelId, Provider = "fake",
                ExternalId = channelId.ToString("N"), AgentId = inboundId,
                OutboundAgentProfile = "convert", CreatedAt = now, UpdatedAt = now });
            seed.AgentTasks.Add(new AgentTask
            {
                Id = sourceTaskId, RootTaskId = sourceTaskId, Title = "source", Goal = sourceSentinel,
                ProjectId = projectId, AgentId = inboundId, WorkingDirectory = workspace.Path,
                Status = AgentTaskStatus.Succeeded, CreatedAt = now,
                InheritedLaunchEnvJson = "{\"SOURCE_INHERITED\":\"" + sourceSentinel + "\"}",
            });
            seed.ChannelOutboundDeliveries.Add(new ChannelOutboundDelivery
            {
                Id = deliveryId, SourceKey = Guid.NewGuid().ToString("N"), ChannelId = channelId,
                ProjectId = projectId, InboundAgentId = inboundId, ConverterAgentId = converterId,
                SourceSessionId = Guid.NewGuid(), SourceTaskId = sourceTaskId,
                SendKind = "main", ProfileName = "convert", PromptRevision = new string('a', 64),
                PromptText = "Convert locally.", Trigger = ChannelOutboundTrigger.EveryAgentReply.ToString(),
                InputPath = snapshot.ReplyPath, InputSha256 = snapshot.ReplySha256,
                State = ChannelOutboundDeliveryState.Pending, CreatedAt = now,
                DeadlineAt = now.AddMinutes(10),
            });
            await seed.SaveChangesAsync();
        }
        var producer = new FakeAntiphonMessagingClient();
        await using (var db = new AppDbContext(options))
        {
            var tasks = new AgentTaskService(new AgentTaskStore(db),
                new DelegationWorkspaceResolver(NullLogger<DelegationWorkspaceResolver>.Instance),
                Options.Create(new DelegationSettings { AllowedRoots = [workspace.Path] }),
                new MockEventBus(), new RecordingSessionStopper(), TimeProvider.System,
                NullLogger<AgentTaskService>.Instance);
            var pump = ChannelOutboundPumpTestFactory.Create(db,
                new OutboundConversionTaskRunner(new OutboundConversionTaskStore(db), new EfUnitOfWork(db), tasks), store, producer,
                Options.Create(new Antiphon.Messaging.Client.AntiphonMessagingOptions()),
                TimeProvider.System, NullLogger<ChannelOutboundDeliveryPump>.Instance, settings);
            (await pump.TickAsync(CancellationToken.None)).ShouldBe(1);
        }
        Guid taskId;
        await using (var db = new AppDbContext(options))
        {
            var delivery = await db.ChannelOutboundDeliveries.AsNoTracking()
                .SingleAsync(d => d.Id == deliveryId);
            delivery.ConversionTaskId.ShouldNotBeNull();
            taskId = delivery.ConversionTaskId.Value;
            (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == taskId))
                .Status.ShouldBe(AgentTaskStatus.Queued);
        }
        var world = CreateDispatcher(schema, new StableDesktopDirectory());
        try
        {
            await world.Dispatcher.TickAsync(CancellationToken.None);
            await using var verify = new AppDbContext(options);
            var task = await verify.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == taskId);
            task.Status.ShouldBe(AgentTaskStatus.Dispatched, task.FailureReason);
            task.AgentSessionId.ShouldNotBeNull();
            task.OutboundDeliveryId.ShouldBe(deliveryId);
            task.Kind.ShouldBe(AgentTaskKind.Worker);
            task.Role.ShouldBe(AgentTaskRole.Custom);
            task.ParentTaskId.ShouldBeNull();
            task.ParentSessionId.ShouldBeNull();
            task.CardId.ShouldBeNull();
            var spec = world.Sink.Specs.ShouldHaveSingleItem();
            spec.Kind.ShouldBe(AgentKind.ClaudeCode);
            spec.Cwd.ShouldBe(workspace.Path);
            spec.Env["ANTIPHON_TASK_KIND"].ShouldBe("Worker");
            spec.Env.Values.ShouldNotContain(sourceSentinel);
            spec.Args.ShouldContain(a => a.Contains("DO NOT SUB-DELEGATE", StringComparison.Ordinal));
            spec.Args.ShouldNotContain(a => a.Contains(sourceSentinel, StringComparison.Ordinal));
            var brief = await verify.SessionQueuedMessages.AsNoTracking()
                .SingleAsync(m => m.ExecutionTaskId == taskId);
            var spillPath = Path.Combine(workspace.Path, ".antiphon",
                $"task-{DelegationReportFormatter.Short(taskId)}-brief.md");
            File.Exists(spillPath).ShouldBeTrue("the normal dispatcher spills the long conversion brief");
            brief.Body.ShouldContain(spillPath);
            var deliveredBrief = await File.ReadAllTextAsync(spillPath);
            deliveredBrief.ShouldContain("Do not dispatch child tasks or send to a channel");
            deliveredBrief.ShouldNotContain(sourceSentinel);
            producer.SentReplies.ShouldBeEmpty();
        }
        finally { await world.Provider.DisposeAsync(); }
    }

    [Test]
    public async Task C796_Legacy_desktop_codex_dispatches()
    {
        foreach (var host in new string?[] { null, "local", "desktop", " Local ", "DESKTOP" })
        foreach (var platform in new[] { RequiredPlatform.Any, RequiredPlatform.Windows })
        foreach (var level in Enum.GetValues<AgentModelLevel>())
        {
            await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
            using var workspace = new TempWorkspace();
            var taskId = await SeedAsync(schema, workspace.Path, host ?? "desktop", platform);
            await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
            var task = await db.AgentTasks.SingleAsync(t => t.Id == taskId);
            task.RunnerId = host;
            task.AgentKind = AgentKind.Codex;
            task.ModelLevel = level;
            // This legacy row tests host admission, not Worktree source-baseline custody.
            // A synthetic Worktree with no repository identity fails the latter before launch.
            task.Workspace = WorkspaceMode.Shared;
            task.WorktreePath = null;
            task.WorktreeBranch = null;
            task.Role = AgentTaskRole.Custom;
            await db.SaveChangesAsync();
            var world = CreateDispatcher(schema, new StableDesktopDirectory());
            try
            {
                var result = await world.Dispatcher.TickAsync(CancellationToken.None);
                await using var read = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
                var stored = await read.AgentTasks.SingleAsync(t => t.Id == taskId);
                var held = await read.AgentTaskEvents.Where(e => e.AgentTaskId == taskId)
                    .Select(e => e.Detail).ToListAsync();
                result.Dispatched.ShouldBe(1, $"host={host ?? "<null>"} platform={platform} level={level} status={stored.Status} runner={stored.RunnerId} reason={stored.FailureReason} result={result} events={string.Join(";", held)}");
                stored.Status.ShouldBe(AgentTaskStatus.Dispatched, stored.FailureReason);
            stored.AgentKind.ShouldBe(AgentKind.Codex);
                stored.RunnerId.ShouldBeNull("legacy desktop aliases are persisted as the canonical desktop binding");
                stored.RemoteWorktreePath.ShouldBeNull();
                held.ShouldNotContain(detail => detail.Contains("remote workspace preparation", StringComparison.OrdinalIgnoreCase));
                stored.RequiredPlatform.ShouldBe(platform);
                stored.ModelLevel.ShouldBe(level);
                stored.AgentSessionId.ShouldNotBeNull();
                (await read.AgentSessions.SingleAsync(s => s.Id == stored.AgentSessionId)).AgentKind.ShouldBe(AgentKind.Codex);
                (await read.AgentTaskEvents.CountAsync(e => e.AgentTaskId == taskId && e.Type == AgentTaskEventType.Dispatched)).ShouldBe(1);
                (await read.SessionQueuedMessages.CountAsync(m => m.ExecutionTaskId == taskId)).ShouldBe(1);
                world.Sink.Specs.ShouldHaveSingleItem().RequiredPlatform.ShouldBe(platform == RequiredPlatform.Windows ? "windows" : null);
            }
            finally { await world.Provider.DisposeAsync(); }
        }
    }

    [Test]
    public async Task C772_Allowed_hosts_and_kinds_still_dispatch()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var host = await PhoneHomeTestHost.StartAsync(connectionString: schema.ConnectionString);
        await using var peer = await host.ConnectPeerAsync(platform: "linux", capabilities: Caps("linux"));
        host.Directory.MarkRecovered(await host.WaitLiveAsync());
        peer.Reply = frame => frame.Operation switch
        {
            PhoneHomeOperation.WorkspaceMirror => new PhoneHomeFrame(PhoneHomeFrameKind.Result,
                frame.Epoch, frame.RequestId, frame.Operation,
                JsonSerializer.SerializeToElement(new PhoneHomeWorkspaceMirrorResponse("/work/worktrees/c772-remote"), PhoneHomeFraming.Json)),
            PhoneHomeOperation.ProviderAuth => new PhoneHomeFrame(PhoneHomeFrameKind.Result,
                frame.Epoch, frame.RequestId, frame.Operation,
                JsonSerializer.SerializeToElement(new RunnerProviderAuthDto("codex", true, "test", null,
                    DateTimeOffset.UtcNow, null), PhoneHomeFraming.Json)),
            _ => null,
        };
        using var workspace = new TempWorkspace();
        var remoteId = await SeedAsync(schema, workspace.Path, host.AllowedRunnerId, RequiredPlatform.Linux);
        await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString)))
        {
            var task = await db.AgentTasks.SingleAsync(t => t.Id == remoteId);
            task.AgentKind = AgentKind.Codex;
            task.Role = AgentTaskRole.Custom;
            await db.SaveChangesAsync();
        }
        var world = CreateDispatcher(schema, host);
        try
        {
            await world.Dispatcher.TickAsync(CancellationToken.None);
            await world.Preparer.WhenIdleAsync();
            await world.Dispatcher.TickAsync(CancellationToken.None);
            await using var read = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
            var stored = await read.AgentTasks.SingleAsync(t => t.Id == remoteId);
            stored.Status.ShouldBe(AgentTaskStatus.Dispatched, stored.FailureReason);
            stored.AgentKind.ShouldBe(AgentKind.Codex);
            stored.RunnerId.ShouldBe(host.AllowedRunnerId);
            world.Sink.Specs.ShouldHaveSingleItem().RequiredPlatform.ShouldBe("linux");
            (await read.SessionQueuedMessages.CountAsync(m => m.ExecutionTaskId == remoteId)).ShouldBe(1);
        }
        finally { await world.Provider.DisposeAsync(); }

        foreach (var kind in new[] { AgentKind.ClaudeCode, AgentKind.Grok })
        {
            await using var desktopSchema = await TestDbFixture.CreateIsolatedSchemaAsync();
            using var desktopWorkspace = new TempWorkspace();
            var taskId = await SeedAsync(desktopSchema, desktopWorkspace.Path, "desktop", RequiredPlatform.Windows);
            await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(desktopSchema.ConnectionString)))
            {
                var task = await db.AgentTasks.SingleAsync(t => t.Id == taskId);
                task.RunnerId = null;
                task.AgentKind = kind;
                task.Role = AgentTaskRole.Custom;
                await db.SaveChangesAsync();
            }
            var desktop = CreateDispatcher(desktopSchema, new StableDesktopDirectory());
            try
            {
                await desktop.Dispatcher.TickAsync(CancellationToken.None);
                await using var read = new AppDbContext(TestDbFixture.CreateDbContextOptions(desktopSchema.ConnectionString));
                var stored = await read.AgentTasks.SingleAsync(t => t.Id == taskId);
                stored.Status.ShouldBe(AgentTaskStatus.Dispatched, kind + ": " + stored.FailureReason);
                stored.RunnerId.ShouldBeNull();
                stored.AgentKind.ShouldBe(kind);
                var spec = desktop.Sink.Specs.ShouldHaveSingleItem();
                spec.RequiredPlatform.ShouldBe("windows");
                if (kind == AgentKind.Grok)
                {
                    spec.GrokRulesPayload.ShouldNotBeNull();
                    var session = await read.AgentSessions.SingleAsync(s => s.Id == stored.AgentSessionId);
                    var refresh = new GrokRulesRefreshService(
                        desktop.Provider.GetRequiredService<IServiceScopeFactory>(),
                        TimeProvider.System, Options.Create(new GrokRulesSettings()));
                    await refresh.QueueLaunchBriefAsync(new GrokRulesStore(read), new EfUnitOfWork(read), session,
                        desktop.Provider.GetRequiredService<SessionMessageQueueService>(), CancellationToken.None);
                }
                var briefCount = kind == AgentKind.Grok
                    ? await read.SessionQueuedMessages.CountAsync(m => m.SourceTaskId == taskId)
                    : await read.SessionQueuedMessages.CountAsync(m => m.ExecutionTaskId == taskId);
                briefCount.ShouldBe(1, kind.ToString());
            }
            finally { await desktop.Provider.DisposeAsync(); }
        }
    }

    /// <summary>
    /// CARD-2948: the released-answer sweep holds the Grok brief lock while it waits for the session's queue gate.
    /// The rules recovery must therefore never wait for that lock while it holds the gate. Postgres cannot see the gate,
    /// so such a pair stands until a command times out.
    /// </summary>
    [Test]
    public async Task Released_answer_and_rules_recovery_of_one_Grok_session_do_not_wait_for_each_other()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var taskId = await SeedAsync(schema, workspace.Path, "desktop", RequiredPlatform.Windows);
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var task = await db.AgentTasks.SingleAsync(t => t.Id == taskId);
        (task.RunnerId, task.AgentKind, task.Role) = (null, AgentKind.Grok, AgentTaskRole.Custom);
        await db.SaveChangesAsync();
        var world = CreateDispatcher(schema, new StableDesktopDirectory());
        try
        {
            await world.Dispatcher.TickAsync(CancellationToken.None);
            await db.Entry(task).ReloadAsync();
            var session = await db.AgentSessions.SingleAsync(s => s.Id == task.AgentSessionId);
            session.GrokRulesState = GrokRulesState.Ready;
            (task.ReleasedSeatAnswer, task.ReleasedSeatAnswerId, task.ReleasedSeatAnswerRoundId) = ("go on", Guid.NewGuid(), Guid.NewGuid());
            (task.ReleasedSeatAnswerTargetAttempt, task.ReleasedSeatAnswerAcceptedAt) = (task.Attempt, DateTime.UtcNow);
            await db.SaveChangesAsync();

            var queue = world.Provider.GetRequiredService<SessionMessageQueueService>();
            var rules = new GrokRulesRefreshService(world.Provider.GetRequiredService<IServiceScopeFactory>(),
                TimeProvider.System, Options.Create(new GrokRulesSettings()));
            // A delivery holds the gate. Recovery comes first, then the sweep.
            var gate = queue.GetLock(session.Id);
            await gate.WaitAsync();
            var recovery = rules.QueueLaunchBriefAsync(new GrokRulesStore(db), new EfUnitOfWork(db), session, queue, CancellationToken.None);
            await Task.Delay(TimeSpan.FromSeconds(1));
            var sweep = world.Dispatcher.RecoverReleasedSeatAnswersAsync(CancellationToken.None);
            await Task.Delay(TimeSpan.FromSeconds(2));
            gate.Release();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var both = Task.WhenAll(recovery, sweep);
            try { await both; }
            catch (Exception ex) { Console.WriteLine("PROBE " + ex.GetBaseException().GetType().Name + ": " + ex.GetBaseException().Message); }
            Console.WriteLine($"PROBE recovery={recovery.Status} sweep={sweep.Status} after {clock.Elapsed.TotalSeconds:0.0} s");

            recovery.IsCompletedSuccessfully.ShouldBeTrue();
            clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(15));
            await using var read = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
            (await read.SessionQueuedMessages.CountAsync(m => m.SourceTaskId == taskId)).ShouldBe(1);
        }
        finally { await world.Provider.DisposeAsync(); }
    }

    /// <summary>
    /// The witness for the fixture's probe-off default: the same desktop Grok dispatch with the
    /// probe on reads only the store it is given. Signed out it still fails before any session;
    /// signed in (a synthetic store, never the host's) it dispatches.
    /// </summary>
    [Test]
    public async Task C772_Desktop_grok_probe_reads_only_its_own_store()
    {
        foreach (var signedIn in new[] { false, true })
        {
            await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
            using var workspace = new TempWorkspace();
            using var grokHome = new TempWorkspace();
            if (signedIn)
                await File.WriteAllTextAsync(Path.Combine(grokHome.Path, "auth.json"),
                    "{\"c772\":{\"key\":\"synthetic\"}}");
            var taskId = await SeedAsync(schema, workspace.Path, "desktop", RequiredPlatform.Windows);
            await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString)))
            {
                var task = await db.AgentTasks.SingleAsync(t => t.Id == taskId);
                task.RunnerId = null;
                task.AgentKind = AgentKind.Grok;
                task.Role = AgentTaskRole.Custom;
                await db.SaveChangesAsync();
            }
            var world = CreateDispatcher(schema, new StableDesktopDirectory(), grokHome: grokHome.Path);
            try
            {
                await world.Dispatcher.TickAsync(CancellationToken.None);
                await using var read = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
                var stored = await read.AgentTasks.SingleAsync(t => t.Id == taskId);
                if (signedIn)
                {
                    stored.Status.ShouldBe(AgentTaskStatus.Dispatched, stored.FailureReason);
                    world.Sink.Specs.ShouldHaveSingleItem();
                }
                else
                {
                    stored.Status.ShouldBe(AgentTaskStatus.Failed);
                    stored.FailureCode.ShouldBe(AgentTaskFailureCode.AuthenticationRequired);
                    stored.FailureReason.ShouldNotBeNull();
                    stored.FailureReason.ShouldContain("ProviderSignInRequired");
                    stored.FailureReason.ShouldContain(Path.Combine(grokHome.Path, "auth.json"));
                    stored.AgentSessionId.ShouldBeNull();
                    world.Sink.Specs.ShouldBeEmpty();
                }
            }
            finally { await world.Provider.DisposeAsync(); }
        }
    }

    [Test]
    public async Task C796_Desktop_codex_existing_session_receives_one_brief()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var sessionId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var taskId = await SeedAsync(schema, workspace.Path, "local", RequiredPlatform.Any);
        var now = DateTime.UtcNow;
        await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString)))
        {
            db.AgentSessions.Add(new AgentSession
            {
                Id = sessionId, DefinitionName = "codex", AgentKind = AgentKind.Codex,
                Status = SessionStatus.Running, Cwd = workspace.Path, Cols = 80, Rows = 24,
                CreatedAt = now, StartedAt = now, LastSeenAt = now,
            });
            db.Agents.Add(new Agent
            {
                Id = agentId, Name = "c772-codex", Slug = "c772-codex", Details = "warm",
                WorkingDirectory = workspace.Path, Status = AgentStatus.Idle, Kind = AgentKind.Codex,
                ModelLevel = AgentModelLevel.Medium, PersistentSessionId = sessionId.ToString("D"),
                CreatedAt = now, UpdatedAt = now,
            });
            var task = await db.AgentTasks.SingleAsync(t => t.Id == taskId);
            task.AgentKind = AgentKind.Codex;
            task.AgentId = agentId;
            task.Workspace = WorkspaceMode.Shared;
            await db.SaveChangesAsync();
        }
        var world = CreateDispatcher(schema, new StableDesktopDirectory());
        try
        {
            await world.Dispatcher.TickAsync(CancellationToken.None);
            await using var read = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
            var stored = await read.AgentTasks.SingleAsync(t => t.Id == taskId);
            stored.Status.ShouldBe(AgentTaskStatus.Dispatched, stored.FailureReason);
            stored.AgentSessionId.ShouldBe(sessionId);
            (await read.AgentSessions.SingleAsync(s => s.Id == sessionId)).Status.ShouldBe(SessionStatus.Running);
            (await read.Agents.SingleAsync(a => a.Id == agentId)).Kind.ShouldBe(AgentKind.Codex);
            var brief = await read.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == sessionId);
            brief.Body.ShouldContain(DelegationReportFormatter.TaskMarker(taskId));
            brief.Body.ShouldNotContain("/compact");
            world.Sink.Specs.ShouldBeEmpty();
        }
        finally { await world.Provider.DisposeAsync(); }
    }

    [Test]
    public async Task Reconnect_platform_change_blocks_launch()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var host = await PhoneHomeTestHost.StartAsync(connectionString: schema.ConnectionString);
        var linux = Caps("linux");
        await using var first = await host.ConnectPeerAsync(platform: "linux", capabilities: linux);
        host.Directory.MarkRecovered(await host.WaitLiveAsync());
        using var workspace = new TempWorkspace();
        var taskId = await SeedAsync(schema, workspace.Path, host.AllowedRunnerId, RequiredPlatform.Linux);
        await first.DisposeAsync();
        await using var windows = await host.ConnectPeerAsync(platform: "windows", capabilities: Caps("windows"));
        host.Directory.MarkRecovered(await host.WaitLiveAsync());
        var (dispatcher, _) = CreateDispatcher(schema, host);

        await dispatcher.TickAsync(CancellationToken.None);

        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var task = await db.AgentTasks.SingleAsync(t => t.Id == taskId);
        task.Status.ShouldBe(AgentTaskStatus.Blocked);
        task.FailureReason.ShouldContain(RunnerPlatformProblems.Mismatch);
        task.RunnerId.ShouldBe(host.AllowedRunnerId);
        task.RequiredPlatform.ShouldBe(RequiredPlatform.Linux);
        windows.Launches.ShouldBeEmpty();
        windows.RequestCount(PhoneHomeOperation.Launch).ShouldBe(0);
        windows.RequestCount(PhoneHomeOperation.LaunchPlatformConstrained).ShouldBe(0);
    }

    [Test]
    public async Task Unavailable_and_unknown_hold_without_reroute()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var host = await PhoneHomeTestHost.StartAsync(connectionString: schema.ConnectionString);
        await using var peer = await host.ConnectPeerAsync(platform: "linux", capabilities: Caps("linux"));
        using var workspace = new TempWorkspace();
        var taskId = await SeedAsync(schema, workspace.Path, host.AllowedRunnerId, RequiredPlatform.Linux);
        var (dispatcher, _) = CreateDispatcher(schema, host);

        await dispatcher.TickAsync(CancellationToken.None);

        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var task = await db.AgentTasks.SingleAsync(t => t.Id == taskId);
        task.Status.ShouldBe(AgentTaskStatus.Queued);
        task.RunnerId.ShouldBe(host.AllowedRunnerId);
        task.RequiredPlatform.ShouldBe(RequiredPlatform.Linux);
        task.FailureReason.ShouldBeNull();
        (await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == taskId && e.Type == AgentTaskEventType.Held))
            .ShouldBeGreaterThan(0);
        peer.Launches.ShouldBeEmpty();
    }

    [Test]
    public async Task Retry_preserves_host_and_requirement()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var kit = DefaultRunnerKit.Create(schema.ConnectionString, defaultRunnerId: null, allowedRunnerId: "server2");
        var id = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await using (var seed = kit.Context())
        {
            seed.AgentTasks.Add(new AgentTask
            {
                Id = id, RootTaskId = id, Title = "retry", Goal = "retry the same host",
                Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Code, AgentKind = AgentKind.Grok,
                ModelLevel = AgentModelLevel.Medium, Workspace = WorkspaceMode.Worktree,
                WorkingDirectory = kit.RepoRoot, RunnerId = "server2",
                RequiredPlatform = RequiredPlatform.Linux, RequirementSource = RequirementSource.Request,
                ObservedPlatform = "linux", Status = AgentTaskStatus.Failed, FailureReason = "boom",
                ReplyTo = AgentTaskReplyTo.None, CreatedAt = now, ConcurrencyToken = Guid.NewGuid(),
            });
            await seed.SaveChangesAsync();
        }

        await using var db = kit.Context();
        var summary = await kit.Service(db).RetryAsync(id, CancellationToken.None);
        summary.RunnerId.ShouldBe("server2");
        summary.RequiredPlatform.ShouldBe(RequiredPlatform.Linux);
        summary.ObservedPlatform.ShouldBe("linux");
        summary.Status.ShouldBe(AgentTaskStatus.Queued);
    }

    [Test]
    public async Task Reroute_cannot_escape_platform()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var kit = DefaultRunnerKit.Create(schema.ConnectionString, defaultRunnerId: null, allowedRunnerId: "server2");
        var id = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await using (var seed = kit.Context())
        {
            seed.AgentTasks.Add(new AgentTask
            {
                Id = id, RootTaskId = id, Title = "reroute", Goal = "stay on the frozen host",
                Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Code, AgentKind = AgentKind.Grok,
                ModelLevel = AgentModelLevel.Medium, Workspace = WorkspaceMode.Worktree,
                WorkingDirectory = kit.RepoRoot, RunnerId = "server2",
                RequiredPlatform = RequiredPlatform.Linux, Status = AgentTaskStatus.Queued,
                ReplyTo = AgentTaskReplyTo.None, CreatedAt = now, ConcurrencyToken = Guid.NewGuid(),
            });
            await seed.SaveChangesAsync();
        }

        await using var db = kit.Context();
        var summary = await kit.Service(db).RerouteAsync(id, AgentKind.Codex, AgentModelLevel.Frontier, CancellationToken.None);
        summary.AgentKind.ShouldBe(AgentKind.Codex);
        summary.RunnerId.ShouldBe("server2");
        summary.RequiredPlatform.ShouldBe(RequiredPlatform.Linux);
    }

    [Test]
    public async Task Reused_process_mismatch_sends_no_input()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var sessionId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString)))
        {
            db.AgentSessions.Add(new AgentSession
            {
                Id = sessionId, DefinitionName = "claude", AgentKind = AgentKind.ClaudeCode,
                Status = SessionStatus.Running, Cwd = workspace.Path, Cols = 80, Rows = 24,
                CreatedAt = now, StartedAt = now, LastSeenAt = now,
            });
            db.Agents.Add(new Agent
            {
                Id = agentId, Name = "warm-c710", Slug = "warm-c710", WorkingDirectory = workspace.Path,
                Details = "warm", Status = AgentStatus.Idle, Kind = AgentKind.ClaudeCode,
                ModelLevel = AgentModelLevel.Medium, IsPoolDelegate = true, PoolIdleSince = now.AddMinutes(-5),
                PoolClaudeEffort = "medium",
                PersistentSessionId = sessionId.ToString("D"), LaunchEnvJson = "{}",
                CreatedAt = now, UpdatedAt = now,
            });
            db.AgentTasks.Add(new AgentTask
            {
                Id = taskId, RootTaskId = taskId, Title = "reuse", Goal = "do not type into the wrong OS",
                Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Code, AgentKind = AgentKind.ClaudeCode,
                ModelLevel = AgentModelLevel.Medium, Workspace = WorkspaceMode.Shared,
                WorkingDirectory = workspace.Path, AgentId = agentId, RequiredPlatform = RequiredPlatform.Linux,
                Status = AgentTaskStatus.Queued, ReplyTo = AgentTaskReplyTo.None,
                CreatedAt = now, ConcurrencyToken = Guid.NewGuid(),
            });
            await db.SaveChangesAsync();
        }

        var directory = new FlippingDirectory();
        var (dispatcher, sink) = CreateDispatcher(schema, directory);
        await dispatcher.TickAsync(CancellationToken.None);

        sink.Inputs.ShouldBeEmpty();
        await using var read = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var task = await read.AgentTasks.SingleAsync(t => t.Id == taskId);
        task.Status.ShouldBe(AgentTaskStatus.Blocked);
        task.FailureReason.ShouldContain(RunnerPlatformProblems.Mismatch);
        task.RequiredPlatform.ShouldBe(RequiredPlatform.Linux);
        task.AgentSessionId.ShouldBeNull();
        var agent = await read.Agents.SingleAsync(a => a.Id == agentId);
        agent.Status.ShouldBe(AgentStatus.Idle);
    }

    [Test]
    public async Task Reused_process_hold_leaves_the_warm_agent_idle()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var sessionId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString)))
        {
            db.AgentSessions.Add(new AgentSession
            {
                Id = sessionId, DefinitionName = "claude", AgentKind = AgentKind.ClaudeCode,
                Status = SessionStatus.Running, Cwd = workspace.Path, Cols = 80, Rows = 24,
                CreatedAt = now, StartedAt = now, LastSeenAt = now,
            });
            db.Agents.Add(new Agent
            {
                Id = agentId, Name = "warm-hold", Slug = "warm-hold", WorkingDirectory = workspace.Path,
                Details = "warm", Status = AgentStatus.Idle, Kind = AgentKind.ClaudeCode,
                ModelLevel = AgentModelLevel.Medium, IsPoolDelegate = true, PoolIdleSince = now.AddMinutes(-5),
                PoolClaudeEffort = "medium",
                PersistentSessionId = sessionId.ToString("D"), LaunchEnvJson = "{}",
                CreatedAt = now, UpdatedAt = now,
            });
            db.AgentTasks.Add(new AgentTask
            {
                Id = taskId, RootTaskId = taskId, Title = "hold", Goal = "do not keep a running agent on a hold",
                Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Code, AgentKind = AgentKind.ClaudeCode,
                ModelLevel = AgentModelLevel.Medium, Workspace = WorkspaceMode.Shared,
                WorkingDirectory = workspace.Path, AgentId = agentId, RequiredPlatform = RequiredPlatform.Linux,
                Status = AgentTaskStatus.Queued, ReplyTo = AgentTaskReplyTo.None,
                CreatedAt = now, ConcurrencyToken = Guid.NewGuid(),
            });
            await db.SaveChangesAsync();
        }

        var (dispatcher, sink) = CreateDispatcher(schema, new HoldingDirectory());
        await dispatcher.TickAsync(CancellationToken.None);

        sink.Inputs.ShouldBeEmpty();
        await using var read = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var task = await read.AgentTasks.SingleAsync(t => t.Id == taskId);
        task.Status.ShouldBe(AgentTaskStatus.Queued);
        task.AgentSessionId.ShouldBeNull();
        task.FailureReason.ShouldBeNull();
        (await read.Agents.SingleAsync(a => a.Id == agentId)).Status.ShouldBe(AgentStatus.Idle);
        (await read.AgentTaskEvents.CountAsync(e => e.AgentTaskId == taskId && e.Type == AgentTaskEventType.Dispatched))
            .ShouldBe(0);
    }

    [Test]
    public async Task Downgrade_never_uses_legacy_launch()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var host = await PhoneHomeTestHost.StartAsync(connectionString: schema.ConnectionString);
        await using var peer = await host.ConnectPeerAsync(platform: "linux", capabilities: Caps("linux"));
        peer.Reply = frame =>
        {
            if (frame.Operation != PhoneHomeOperation.LaunchPlatformConstrained)
                return null;
            return new PhoneHomeFrame(
                PhoneHomeFrameKind.Error, frame.Epoch, frame.RequestId, frame.Operation,
                ErrorCode: PhoneHomeProblemTypes.UnsupportedOperation,
                ErrorDetail: "old peer", StatusCode: 404);
        };
        host.Directory.MarkRecovered(await host.WaitLiveAsync());
        var client = (PhoneHomeRunnerClient)host.Directory.Resolve(host.AllowedRunnerId);
        var refused = await Should.ThrowAsync<Antiphon.Server.Application.Exceptions.ConflictException>(() =>
            client.StartAsync(Guid.NewGuid(), new AgentLaunchSpec(
                DefinitionName: "claude", Kind: AgentKind.ClaudeCode, Exe: "claude", Args: [],
                Env: new Dictionary<string, string>(), Cwd: "/work", Cols: 80, Rows: 24,
                RequiredPlatform: RunnerPlatformWire.Linux), CancellationToken.None));
        refused.Code.ShouldBe(RunnerPlatformProblems.EnforcementUnsupported);
        peer.RequestCount(PhoneHomeOperation.Launch).ShouldBe(0);
        peer.RequestCount(PhoneHomeOperation.LaunchPlatformConstrained).ShouldBe(1);

        using var workspace = new TempWorkspace();
        var taskId = await SeedAsync(schema, workspace.Path, host.AllowedRunnerId, RequiredPlatform.Linux);
        await peer.DisposeAsync();
        await using var old = await host.ConnectPeerAsync(platform: "linux");
        var (dispatcher, _) = CreateDispatcher(schema, host);
        await dispatcher.TickAsync(CancellationToken.None);
        old.RequestCount(PhoneHomeOperation.Launch).ShouldBe(0);
        old.RequestCount(PhoneHomeOperation.LaunchPlatformConstrained).ShouldBe(0);
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var task = await db.AgentTasks.SingleAsync(t => t.Id == taskId);
        task.RunnerId.ShouldBe(host.AllowedRunnerId);
        task.Status.ShouldNotBe(AgentTaskStatus.Dispatched);
    }

    private static RunnerCapabilitiesDto Caps(string platform) => new(
        "InboxConhost", "inbox", "test", false, Features: [RunnerPlatformWire.Feature], Platform: platform);

    private static async Task<Guid> SeedAsync(
        IsolatedTestSchema schema, string path, string runnerId, RequiredPlatform platform)
    {
        var id = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        db.AgentTasks.Add(new AgentTask
        {
            Id = id, RootTaskId = id, Title = "dispatch", Goal = "dispatch",
            Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Code, AgentKind = AgentKind.ClaudeCode,
            ModelLevel = AgentModelLevel.Medium, Workspace = WorkspaceMode.Worktree,
            WorkingDirectory = path, WorktreePath = path, WorktreeBranch = $"feat/card-task-{id.ToString("N")[..8]}",
            RunnerId = runnerId, RequiredPlatform = platform, Status = AgentTaskStatus.Queued,
            ReplyTo = AgentTaskReplyTo.None, CreatedAt = now, ConcurrencyToken = Guid.NewGuid(),
        });
        await db.SaveChangesAsync();
        return id;
    }

    private static DispatchWorld CreateDispatcher(
        IsolatedTestSchema schema, PhoneHomeTestHost host) =>
        CreateDispatcher(schema, host.Directory, host.AllowedRunnerId);

    /// <summary>
    /// A null <paramref name="grokHome"/> turns the desktop Grok credential probe off: these
    /// tests are about host admission, and the probe would otherwise read the host user's real
    /// store (a Windows host with no Grok login failed C772 on that). A non-null one turns the
    /// probe on against that store only.
    /// </summary>
    private static DispatchWorld CreateDispatcher(
        IsolatedTestSchema schema, ISessionRunnerDirectory directory, string allowedRunnerId = "server2",
        string? grokHome = null)
    {
        var sink = new RecordingSink();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseNpgsql(schema.ConnectionString, n =>
        {
            n.MigrationsAssembly(AppDbContext.MigrationsAssembly);
            n.SetPostgresVersion(16, 0);
        }));
        services.AddSingleton<IEventBus, MockEventBus>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Options.Create(new SupervisionSettings()));
        services.AddSingleton(Options.Create(new ChannelBridgeSettings()));
        services.AddSingleton(Options.Create(new DelegationSettings { MaxConcurrentTasks = 512, AllowedRoots = ["C:\\", "/"] }));
        services.AddSingleton(Options.Create(new AgentSessionSettings()));
        services.AddOptions<AgentRegistrySettings>().Configure(s =>
        {
            s.DefaultDefinition = "claude";
            s.Definitions["claude"] = new AgentDefinition { Kind = "ClaudeCode", Exe = "claude" };
            s.Definitions["grok"] = new AgentDefinition { Kind = "Grok", Exe = "grok" };
            s.Definitions["codex"] = new AgentDefinition { Kind = "Codex", Exe = "codex" };
            s.GrokCredentialProbeEnabled = grokHome is not null;
            if (grokHome is not null)
            {
                s.Definitions["grok"].Env = new Dictionary<string, string>
                {
                    ["GROK_HOME"] = grokHome, ["GROK_AUTH_PATH"] = Path.Combine(grokHome, "auth.json"),
                };
            }
        });
        services.AddSingleton<AgentRegistry>();
        services.AddSingleton<AgentSessionLaunchQueue>();
        services.TryAddScoped<IAgentSessionLaunchQueueStore, AgentSessionLaunchQueueStore>();
        services.AddSingleton<AgentSessionRuntime>();
        services.TryAddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
        services.TryAddScoped<ISessionMessageQueueStore, SessionMessageQueueStore>();
        services.AddSingleton<SessionMessageQueueService>();
        services.AddSingleton<IDelegateSessionStopper, RecordingSessionStopper>();
        services.AddSingleton<DelegationWorkspaceResolver>();
        services.AddDelegationWorktreeGraph(new GitSettings
        {
            WorktreeBasePath = Path.Combine(Path.GetTempPath(), $"antiphon-c710-dispatch-{Guid.NewGuid():N}"),
        });
        services.AddSingleton(Options.Create(new PhoneHomeRunnerSettings
        {
            Enabled = true, AllowedRunnerId = allowedRunnerId, AllowDelegatedTasks = true,
            HostWorkspaceRoot = "/", CallbackOrigin = "https://antiphon.test", SharedSecret = "x",
        }));
        services.AddSingleton<PhoneHomeLaunchPolicy>();
        services.AddSingleton(directory);
        services.AddSingleton<ILandingGit, NoGit>();
        services.AddSingleton<RemoteWorkspaceService>();
        services.AddSingleton<RemoteWorkspacePreparer>();
        services.TryAddScoped<IRemoteWorkspaceReadinessStore, RemoteWorkspaceReadinessStore>();
        services.TryAddScoped<RemoteWorkspaceReadiness>();
        services.AddScoped<IRemoteWorkspacePreparationStore, RemoteWorkspacePreparationPersistence>();
        services.AddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddSingleton<IAgentTaskLaunchSink>(sink);
        services.TryAddScoped<IAgentTaskStore, AgentTaskStore>();
        services.AddScoped<AgentTaskService>();
        services.AddPhase9DispatcherStore();
        services.AddScoped<AgentTaskDispatcher>();
        var provider = services.BuildServiceProvider();
        return new DispatchWorld(provider.CreateScope().ServiceProvider.GetRequiredService<AgentTaskDispatcher>(),
            sink, provider.GetRequiredService<RemoteWorkspacePreparer>(), provider);
    }

    private sealed record DispatchWorld(AgentTaskDispatcher Dispatcher, RecordingSink Sink,
        RemoteWorkspacePreparer Preparer, ServiceProvider Provider)
    {
        public void Deconstruct(out AgentTaskDispatcher dispatcher, out RecordingSink sink)
        {
            dispatcher = Dispatcher;
            sink = Sink;
        }
    }

    private sealed class RecordingSink : IAgentTaskLaunchSink
    {
        public List<string> Inputs { get; } = [];
        public List<AgentLaunchSpec> Specs { get; } = [];
        public void Enqueue(Guid sessionId, Guid agentId, DateTime acceptedGeneration, AgentLaunchSpec spec)
        {
            Inputs.Add(spec.RequiredPlatform ?? "");
            Specs.Add(spec);
        }
    }

    private sealed class FlippingDirectory : ISessionRunnerDirectory
    {
        private int _calls;
        public ISessionRunnerClient Local { get; } = new PhoneHomeTestHost.RecordingLocalClient();
        public IReadOnlyList<string> KnownRunnerIds => ["desktop"];
        public Guid? GetLiveStoreId(string? runnerId) => null;
        public Task<RunnerDescriptor?> DescribeAsync(string? runnerId, CancellationToken ct)
        {
            var platform = Interlocked.Increment(ref _calls) == 1 ? "linux" : "windows";
            return Task.FromResult<RunnerDescriptor?>(new RunnerDescriptor(
                "desktop", "Desktop", platform, DateTimeOffset.UtcNow, true, true, false, null,
                new RunnerCapabilitiesDto("InboxConhost", "inbox", "test", false,
                    Features: [RunnerPlatformWire.Feature], Platform: platform)));
        }
        public ISessionRunnerClient Resolve(string? runnerId) => Local;
        public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult<SessionRunnerOwner?>(null);
        public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult<SessionRunnerBinding>(SessionRunnerBinding.Missing.Instance);
        public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct) =>
            Task.FromResult<RunnerInventory>(new RunnerInventory.Unavailable("unused"));
    }

    private sealed class HoldingDirectory : ISessionRunnerDirectory
    {
        private int _calls;
        public ISessionRunnerClient Local { get; } = new PhoneHomeTestHost.RecordingLocalClient();
        public IReadOnlyList<string> KnownRunnerIds => ["desktop"];
        public Guid? GetLiveStoreId(string? runnerId) => null;
        public Task<RunnerDescriptor?> DescribeAsync(string? runnerId, CancellationToken ct)
        {
            var eligible = Interlocked.Increment(ref _calls) == 1;
            return Task.FromResult<RunnerDescriptor?>(new RunnerDescriptor(
                "desktop", "Desktop", "linux", DateTimeOffset.UtcNow, eligible, eligible, !eligible, null,
                new RunnerCapabilitiesDto("InboxConhost", "inbox", "test", false,
                    Features: [RunnerPlatformWire.Feature], Platform: "linux")));
        }
        public ISessionRunnerClient Resolve(string? runnerId) => Local;
        public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult<SessionRunnerOwner?>(null);
        public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult<SessionRunnerBinding>(SessionRunnerBinding.Missing.Instance);
        public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct) =>
            Task.FromResult<RunnerInventory>(new RunnerInventory.Unavailable("unused"));
    }

    private sealed class StableDesktopDirectory : ISessionRunnerDirectory
    {
        public ISessionRunnerClient Local { get; } = new PhoneHomeTestHost.RecordingLocalClient();
        public IReadOnlyList<string> KnownRunnerIds => ["desktop"];
        public Guid? GetLiveStoreId(string? runnerId) => null;
        public Task<RunnerDescriptor?> DescribeAsync(string? runnerId, CancellationToken ct) =>
            Task.FromResult<RunnerDescriptor?>(new RunnerDescriptor(
                "desktop", "Desktop", "windows", DateTimeOffset.UtcNow, true, true, false, 4,
                Caps("windows")));
        public ISessionRunnerClient Resolve(string? runnerId) => Local;
        public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult<SessionRunnerOwner?>(null);
        public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult<SessionRunnerBinding>(SessionRunnerBinding.Missing.Instance);
        public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct) =>
            Task.FromResult<RunnerInventory>(new RunnerInventory.Unavailable("unused"));
    }

    private sealed class TempWorkspace : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("antiphon-c710-dispatch").FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    private sealed class NoGit : ILandingGit
    {
        public Task<LandingGitResult> RunAsync(string repository, IReadOnlyList<string> arguments, CancellationToken ct) =>
            Task.FromResult(new LandingGitResult(0,
                arguments.Count == 3 && arguments[0] == "remote" && arguments[1] == "get-url" && arguments[2] == "origin"
                    ? "https://github.com/example/antiphon.git"
                    : new string('1', 40), ""));
        public Task<LandingGitResult> RunOwnedAsync(string repository, IReadOnlyList<string> arguments, Func<int, long, CancellationToken, Task> started, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool?> IsProcessAliveAsync(int processId, long startTicks, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> CanonicalDirectoryAsync(string path, CancellationToken ct) => Task.FromResult(path);
        public Task<string> CommonDirectoryAsync(string repository, CancellationToken ct) => Task.FromResult(repository);
        public Task<bool> HasActiveSequencerAsync(string repository, CancellationToken ct) => Task.FromResult(false);
        public Task<IReadOnlyList<LandingRegistration>> RegistrationsAsync(string repository, CancellationToken ct) => Task.FromResult<IReadOnlyList<LandingRegistration>>([]);
        public Task<LandSourceInspection> InspectAsync(LandSourceCoordinates coordinates, CancellationToken ct) => throw new NotSupportedException();
        public Task<LandingDestination> DestinationAsync(string repository, string targetFullRef, CancellationToken ct) => throw new NotSupportedException();
        public Task<LandingRemoteObservation> ObserveAsync(string repository, LandingDestination destination, string sourceSha, string observationRef, CancellationToken ct) => throw new NotSupportedException();
        public Task<LandingSourceObservation> ObserveSourceAsync(string repository, string sourceFullRef, string observationPrefix, CancellationToken ct) => throw new NotSupportedException();
        public Task<LandingGitResult> PinAsync(string repository, string recoveryRef, string sha, CancellationToken ct) => throw new NotSupportedException();
        public Task<LandingGitResult> PushAsync(string repository, LandingDestination destination, string sha, CancellationToken ct) => throw new NotSupportedException();
        public Task<LandingGitResult> PushOwnedAsync(string repository, LandingDestination destination, string sha, Func<int, long, CancellationToken, Task> started, CancellationToken ct) => throw new NotSupportedException();
        public Task<LandingIndexLockObservation> InspectIndexLockAsync(string checkout, CancellationToken ct) => throw new NotSupportedException();
    }
}