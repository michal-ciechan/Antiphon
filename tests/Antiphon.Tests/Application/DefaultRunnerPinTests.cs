using Microsoft.Extensions.DependencyInjection.Extensions;
using Antiphon.Server.Composition;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Git;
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
/// CARD-0659 V-3. The default host is chosen from the kind the routing pins and walks actually
/// settled on, never from the raw request: a pin that lands on Codex, Grok or Claude takes the
/// default, a Required-pin conflict refuses before any placement,
/// and an exhausted walk preserves normal placement while remaining Blocked. SourceLanding uses the SELECTED host's custody: a valid
/// Mutation shape can take the default, the dispatch gate admits it, and custody admission asks
/// that runner and refuses rather than falling back.
/// </summary>
[Category("Integration")]
public sealed class DefaultRunnerPinTests
{
    [Test]
    public async Task Kind_pin_is_resolved_before_host()
    {
        foreach (var (row, pin, request, hold, expectedKind, expectedRunner, reason) in new (string, PutRoutingPinRequest, CreateAgentTaskRequest, string?, AgentKind, string?, string)[]
                 {
                     ("preferred pin on Codex takes the default",
                         Pin(RoutingPinStrength.Preferred, (AgentKind.Codex, AgentModelLevel.High)),
                         Code("c659 prefer codex"), null, AgentKind.Codex, "server2", "eligible"),
                     ("required pin on Codex takes the default",
                         Pin(RoutingPinStrength.Required, (AgentKind.Codex, AgentModelLevel.High)),
                         Code("c659 require codex"), null, AgentKind.Codex, "server2", "eligible"),
                     ("preferred pin on Grok takes the default",
                         Pin(RoutingPinStrength.Preferred, (AgentKind.Grok, AgentModelLevel.High)),
                         Code("c659 prefer grok"), null, AgentKind.Grok, "server2", "eligible"),
                     ("required pin on Claude takes the default",
                         Pin(RoutingPinStrength.Required, (AgentKind.ClaudeCode, AgentModelLevel.High)),
                         Code("c659 require claude"), null, AgentKind.ClaudeCode, "server2", "eligible"),
                     ("multi-candidate: held Claude head, final Grok takes the default",
                         Pin(RoutingPinStrength.Required, (AgentKind.ClaudeCode, AgentModelLevel.Frontier), (AgentKind.Grok, AgentModelLevel.Frontier)),
                         Code("c659 walk to grok"), "fable", AgentKind.Grok, "server2", "eligible"),
                     ("multi-candidate: held Claude head, final Codex takes the default",
                         Pin(RoutingPinStrength.Required, (AgentKind.ClaudeCode, AgentModelLevel.Frontier), (AgentKind.Codex, AgentModelLevel.Frontier)),
                         Code("c659 walk to codex"), "fable", AgentKind.Codex, "server2", "eligible"),
                     ("ignored Codex pin: the request's Claude takes the default",
                         Pin(RoutingPinStrength.Required, (AgentKind.Codex, AgentModelLevel.High)),
                         Code("c659 ignore pin", AgentKind.ClaudeCode) with { IgnoreRoutingPin = true },
                         null, AgentKind.ClaudeCode, "server2", "eligible"),
                 })
        {
            await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
            var kit = DefaultRunnerKit.Create(schema.ConnectionString, defaultRunnerId: "server2");
            await using var db = kit.Context();
            await Pins(db).UpsertAsync(pin, null, CancellationToken.None);
            if (hold is not null)
                await SeedHoldAsync(db, AgentKind.ClaudeCode, hold);

            var created = await RoutedService(kit, db).CreateAsync(request, kit.Caller, CancellationToken.None);

            var saved = await kit.ReadAsync(created.Id);
            saved.Task.AgentKind.ShouldBe(expectedKind, row);
            saved.Task.RunnerId.ShouldBe(expectedRunner, row);
            saved.Task.Workspace.ShouldBe(WorkspaceMode.Worktree, row);
            saved.Created.ShouldContain(
                $"runner source=default requested=unset default=server2 selected={expectedRunner ?? "local"} reason={reason}",
                Case.Sensitive, row);
            DefaultRunnerKit.Occurrences(saved.Created, "runner source=").ShouldBe(1, row);
            saved.Warnings.ShouldNotContain(w => w.Contains("Default runner", StringComparison.Ordinal), row);
            var resolves = expectedRunner is null ? 0 : expectedKind == AgentKind.Codex ? 2 : 1;
            kit.Directory.ResolveCalls.Count.ShouldBe(resolves,
                row + ": readiness once, plus the Codex login probe when that kind is placed on the runner");
        }
    }

    [Test]
    public async Task Agent_pin_reuses_workspace_with_local_sentinel()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var kit = DefaultRunnerKit.Create(schema.ConnectionString, defaultRunnerId: "server2");
        var standing = await kit.SeedStandingAgentAsync();
        await using var db = kit.Context();
        await Pins(db).UpsertAsync(new PutRoutingPinRequest(
            AgentTaskRole.Code, Provenance: RoutingPinProvenance.Human, Strength: RoutingPinStrength.Preferred,
            AgentId: standing.Id, Reason: "c659 seat pin"), null, CancellationToken.None);
        var service = RoutedService(kit, db);

        foreach (var (row, runnerId, audit) in new (string, string?, string)[]
                 {
                     ("-Local with a configured agent pin", "local",
                         "runner source=explicit-local requested=local default=server2 selected=local reason=local_requested"),
                     ("omitted runner with a configured agent pin", null,
                         "runner source=existing-process requested=unset default=server2 selected=local reason=existing_process"),
                 })
        {
            var created = await service.CreateAsync(
                new CreateAgentTaskRequest("c659 seat " + Guid.NewGuid().ToString("N"), Role: AgentTaskRole.Code, RunnerId: runnerId),
                kit.Caller, CancellationToken.None);

            var saved = await kit.ReadAsync(created.Id);
            saved.Task.AgentId.ShouldBe(standing.Id, row);
            saved.Task.Workspace.ShouldBe(WorkspaceMode.Shared,
                row + ": CARD-0644 reuses the pinned agent's checkout; the local sentinel must not defeat that");
            saved.Task.RunnerId.ShouldBeNull(row);
            saved.Created.ShouldContain(audit, Case.Sensitive, row);
            DefaultRunnerKit.Occurrences(saved.Created, "runner source=").ShouldBe(1, row);
        }

        kit.Directory.ResolveCalls.ShouldBeEmpty("an agent-pinned task never consults the readiness gate");
    }

    [Test]
    public async Task Required_pin_conflict_is_unchanged()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var kit = DefaultRunnerKit.Create(schema.ConnectionString, defaultRunnerId: "server2");
        await using var db = kit.Context();
        await Pins(db).UpsertAsync(
            Pin(RoutingPinStrength.Required, (AgentKind.ClaudeCode, AgentModelLevel.Frontier), (AgentKind.ClaudeCode, AgentModelLevel.High)),
            null, CancellationToken.None);
        var service = RoutedService(kit, db);
        var before = await kit.TaskCountAsync();

        // A request that disagrees with a Required pin is refused exactly as before, with or
        // without a runner in play.
        foreach (var runnerId in new string?[] { null, "local", "server2" })
        {
            var refused = await Should.ThrowAsync<RoutingPinConflictException>(() => service.CreateAsync(
                Code("c659 conflict", AgentKind.Grok) with { RunnerId = runnerId }, kit.Caller, CancellationToken.None));
            refused.Code.ShouldBe("routing_pin_conflict", runnerId ?? "<omitted>");
        }

        (await kit.TaskCountAsync()).ShouldBe(before, "a pin conflict inserts nothing");
        kit.Directory.ResolveCalls.ShouldBeEmpty("a pin conflict refuses before any runner selection");

        // Every Required candidate held: placement still follows the remote default.
        // The metadata head is not a chosen provider; the durable task remains Blocked.
        await SeedHoldAsync(db, AgentKind.ClaudeCode, "fable");
        await SeedHoldAsync(db, AgentKind.ClaudeCode, "opus");
        var blocked = await service.CreateAsync(Code("c659 exhausted"), kit.Caller, CancellationToken.None);

        var saved = await kit.ReadAsync(blocked.Id);
        saved.Task.Status.ShouldBe(AgentTaskStatus.Blocked);
        saved.Task.FailureReason.ShouldNotBeNull().ShouldStartWith(ComplexityRoutingService.RoutingExhaustedPrefix);
        saved.Task.RunnerId.ShouldBe("server2", "any-runner");
        saved.Created.ShouldContain(
            "runner source=default requested=unset default=server2 selected=server2 reason=eligible", Case.Sensitive);
        kit.Directory.ResolveCalls.ShouldBe(["server2"], "normal readiness observation");
        kit.Directory.Client.Providers.ShouldBeEmpty("provider-probe-count");

        // CARD-0660: explicit remote + Codex is admitted and keeps the named runner.
        var codexRemote = await service.CreateAsync(
            new CreateAgentTaskRequest("c659 codex remote", Role: AgentTaskRole.Review, AgentKind: AgentKind.Codex,
                Workspace: WorkspaceMode.Worktree, RunnerId: "server2"),
            kit.Caller, CancellationToken.None);
        (await kit.ReadAsync(codexRemote.Id)).Task.RunnerId.ShouldBe("server2");
    }

    [Test]
    public async Task SourceLanding_uses_selected_host_custody()
    {
        var kit = DefaultRunnerKit.Create("unused", defaultRunnerId: "server2");
        var phoneHome = new PhoneHomeLaunchPolicy(Options.Create(kit.PhoneHome));
        var policy = new DefaultRunnerRoutingPolicy(kit.Settings, phoneHome, kit.Directory);
        var unset = RunnerRequestIntent.Parse(null);

        // The valid SourceLanding shape (fresh Worker/Mutation/Worktree, Grok or Claude) takes the
        // eligible default like any other fresh task: create admission and dispatch agree.
        foreach (var kind in new[] { AgentKind.Grok, AgentKind.ClaudeCode })
        {
            var decision = policy.Decide(unset, new DefaultRunnerShape(
                WorkspaceMode.Worktree, kind, AgentTaskKind.Worker, AgentTaskRole.Mutation,
                ExistingProcess: false, SourceLanding: true)).ShouldNotBeNull();
            decision.SelectedRunnerId.ShouldBe("server2", kind.ToString());
            decision.AuditSegment.ShouldBe(
                "runner source=default requested=unset default=server2 selected=server2 reason=eligible", kind.ToString());
            decision.Warn.ShouldBeFalse(kind.ToString());
        }

        // An invalid SourceLanding role never selects a runner (create refuses that shape anyway).
        policy.Decide(unset, new DefaultRunnerShape(
                WorkspaceMode.Worktree, AgentKind.Grok, AgentTaskKind.Worker, AgentTaskRole.Code,
                ExistingProcess: false, SourceLanding: true))
            .ShouldNotBeNull().SelectedRunnerId.ShouldBeNull("a non-Mutation SourceLanding shape stays local");
        // Codex SourceLanding stays local.
        policy.Decide(unset, new DefaultRunnerShape(
                WorkspaceMode.Worktree, AgentKind.Codex, AgentTaskKind.Worker, AgentTaskRole.Mutation,
                ExistingProcess: false, SourceLanding: true))
            .ShouldNotBeNull().Reason.ShouldBe("kind_not_supported");

        // The dispatch gate admits the runner-bound SourceLanding Mutation that create admitted
        // (Cut B's runner custody), so an explicit or selected remote Mutation is not refused at
        // launch after create accepted it.
        var pool = new Agent
        {
            Id = Guid.NewGuid(),
            RunnerId = "server2",
            IsPoolDelegate = true,
            WorkingDirectory = kit.RepoRoot,
        };
        foreach (var kind in new[] { AgentKind.Grok, AgentKind.ClaudeCode })
        {
            Should.NotThrow(() => phoneHome.RefuseUnsupportedStart(pool, cardStart: false, delegatedTask: true,
                worktree: true, sourceLanding: true, onAgent: false, SessionBackend.PtyHost, kind, customWrapper: null),
                kind.ToString());
        }
        // Everything else about the remote shape is still refused at the gate.
        Should.Throw<ConflictException>(() => phoneHome.RefuseUnsupportedStart(pool, false, delegatedTask: true,
                worktree: false, sourceLanding: true, false, SessionBackend.PtyHost, AgentKind.Grok, null))
            .Code.ShouldBe("phone_home_worktree_refused");
        Should.Throw<ConflictException>(() => phoneHome.RefuseUnsupportedStart(pool, false, delegatedTask: true,
                worktree: true, sourceLanding: true, false, SessionBackend.PtyHost, AgentKind.Codex, null))
            .Code.ShouldBe("phone_home_kind_refused");
        // A runner-bound NAMED agent still has no SourceLanding shape.
        var named = new Agent { Id = Guid.NewGuid(), RunnerId = "server2", WorkingDirectory = kit.RepoRoot };
        Should.Throw<ConflictException>(() => phoneHome.RefuseUnsupportedStart(named, false, delegatedTask: false,
                worktree: false, sourceLanding: true, false, SessionBackend.PtyHost, AgentKind.Grok, null))
            .Code.ShouldBe("phone_home_sourcelanding_refused");

        // Custody admission asks the SELECTED runner, and a runner without custody is a refusal,
        // never a quiet fall back to the desktop's store.
        var admission = new SourceLandingAdmission(null!, null!, null!, null!, kit.Directory);
        var noCustody = await Should.ThrowAsync<ConflictException>(
            () => admission.RequireSupportAsync("server2", CancellationToken.None));
        noCustody.Code.ShouldBe("verification_custody_unsupported_backend");
        kit.Directory.ResolveCalls[^1].ShouldBe("server2");
        kit.Directory.ResolveCalls.ShouldNotContain((string?)null, "custody was never asked of the desktop");

        // An offline selected runner is the directory's own refusal, not a local answer.
        var offline = DefaultRunnerKit.Create("unused", defaultRunnerId: "server2", eligible: false);
        (await Should.ThrowAsync<ServiceUnavailableException>(
                () => new SourceLandingAdmission(null!, null!, null!, null!, offline.Directory).RequireSupportAsync("server2", CancellationToken.None)))
            .Code.ShouldBe(PhoneHomeProblemTypes.Unavailable);
    }

    /// <summary>
    /// Review 5de2b154 item 2: producer to recipient for a runner-bound SourceLanding Mutation.
    /// The real create (default runner selected, custody asked of THAT runner), the real dispatcher
    /// (remote snapshot created and validated through the typed phone-home operations, custody
    /// reservation, launch spec projection), the real launch-time custody preparation and the
    /// real phone-home client carrying the binding to the runner socket.
    ///
    /// Where the harness stops: the runner is <see cref="PhoneHomeScriptedPeer"/>, which answers
    /// each typed frame with scripted results. Nothing runs the runner's own command dispatcher,
    /// custody backend (cgroup/job admission of the binding), git snapshot, pty or Claude process,
    /// so there is no transcript and no UserPrompt receipt. The last proven hop is the Launch frame
    /// received at the runner socket carrying this execution's binding and the snapshot cwd.
    /// </summary>
    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task SourceLanding_mutation_reaches_runner_launch_with_binding()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var root = new TempRoot();
        var source = await SeedPublishedSourceAsync(schema, root.Path);
        await using var host = await PhoneHomeTestHost.StartAsync();
        await using var peer = await host.ConnectPeerAsync();
        var live = await host.WaitLiveAsync();
        host.Directory.MarkRecovered(live);
        var runner = new ScriptedSnapshotRunner(host);
        peer.Reply = runner.Reply;

        var sink = new RecordingLaunchSink();
        await using var services = SourceLandingDispatchGraph(schema, root.Path, host, sink);

        // Producer: an omitted runner on the valid SourceLanding shape takes the default runner.
        Guid taskId;
        await using (var scope = services.CreateAsyncScope())
        {
            var summary = await scope.ServiceProvider.GetRequiredService<AgentTaskService>().CreateAsync(
                source.Request, source.Caller, CancellationToken.None);
            taskId = summary.Id;
        }

        await using (var db = Context(schema))
        {
            var queued = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == taskId);
            queued.RunnerId.ShouldBe(host.AllowedRunnerId, "the default runner was selected for the Mutation");
            queued.SourceLandingSha.ShouldNotBeNull();
            queued.Status.ShouldBe(AgentTaskStatus.Queued, queued.FailureReason);
            (await db.AgentTaskEvents.AsNoTracking().SingleAsync(e => e.AgentTaskId == taskId
                    && e.Type == AgentTaskEventType.Created)).Detail.ShouldNotBeNull()
                .ShouldContain($"runner source=default requested=unset default={host.AllowedRunnerId} "
                    + $"selected={host.AllowedRunnerId} reason=eligible");
        }

        // Dispatch: snapshot on the runner, custody reservation, projected launch spec.
        await using (var scope = services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().TickAsync(CancellationToken.None);

        await using var verify = Context(schema);
        var task = await verify.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == taskId);
        task.Status.ShouldBe(AgentTaskStatus.Dispatched, task.FailureReason);
        var snapshot = runner.Created.ShouldNotBeNull("the snapshot is created on the runner, not the desktop");
        runner.CreatedSha.ShouldBe(task.SourceLandingSha);
        task.WorktreePath.ShouldBe(snapshot.WorktreePath);
        task.RemoteWorktreePath.ShouldBe(snapshot.WorktreePath);
        task.VerificationCreationJson.ShouldBe(JsonSerializer.Serialize(snapshot));
        peer.RequestCount(PhoneHomeOperation.WorkspaceMirror).ShouldBe(0, "a SourceLanding Mutation runs in its snapshot, never a mirror");
        var session = await verify.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == task.AgentSessionId);
        session.RunnerId.ShouldBe(host.AllowedRunnerId);
        session.RunnerCwd.ShouldBe(snapshot.WorktreePath);
        var execution = await verify.VerificationExecutions.AsNoTracking().SingleAsync(e => e.TaskId == taskId);
        execution.SessionId.ShouldBe(session.Id);

        var launch = sink.Specs.ShouldHaveSingleItem();
        var binding = launch.VerificationBinding.ShouldNotBeNull("the projected launch keeps the reservation's binding");
        binding.ExecutionId.ShouldBe(execution.Id);
        binding.Source.TaskId.ShouldBe(taskId);
        binding.Source.LandedSha.ShouldBe(task.SourceLandingSha);
        binding.Creation.ShouldBe(snapshot);
        binding.Backend.ShouldBe(VerificationCustodyBackends.LinuxCgroup, "custody is the selected runner's, not the desktop's");
        binding.RunnerStoreId.ShouldBe(host.StoreId);
        launch.Cwd.ShouldBe(snapshot.WorktreePath);
        launch.Exe.ShouldBe("claude");
        launch.Backend.ShouldBe(SessionBackend.PtyHost);

        // Recipient: launch-time custody preparation, then the phone-home client to the runner.
        await using (var scope = services.CreateAsyncScope())
        {
            var prepared = await scope.ServiceProvider.GetRequiredService<VerificationExecutionService>()
                .PrepareLaunchAsync(session, launch, CancellationToken.None);
            prepared.VerificationBinding.ShouldBe(binding);
            await new PhoneHomeRunnerClient(live).StartAsync(session.Id, prepared, CancellationToken.None);
        }

        var started = peer.Launches.ShouldHaveSingleItem().Payload!.Value
            .Deserialize<RunnerLaunchRequest>(PhoneHomeFraming.Json)!;
        started.SessionId.ShouldBe(session.Id);
        started.Cwd.ShouldBe(snapshot.WorktreePath);
        started.VerificationBinding.ShouldBe(binding, "the runner receives exactly the reserved binding");
        await using var after = Context(schema);
        (await after.VerificationExecutions.AsNoTracking().SingleAsync(e => e.Id == execution.Id))
            .RunnerCallIntentAt.ShouldNotBeNull("the runner-call intent is recorded before the launch frame");
    }

    /// <summary>
    /// Review 12773346: the runner drops after it created and validated the snapshot but before the
    /// dispatcher's own validation re-resolves it. That re-resolution goes through
    /// <see cref="VerificationWorkspaceDirectory"/>, whose answer for an unavailable remote runner is
    /// the phone-home 503: the dispatch refuses, the desktop workspace is never asked about a
    /// runner-side path, and nothing is launched.
    /// </summary>
    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task SourceLanding_runner_disconnect_before_dispatch_validation_refuses_without_local_fallback()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var root = new TempRoot();
        var source = await SeedPublishedSourceAsync(schema, root.Path);
        await using var host = await PhoneHomeTestHost.StartAsync();
        await using var peer = await host.ConnectPeerAsync();
        var live = await host.WaitLiveAsync();
        host.Directory.MarkRecovered(live);
        // The creation-time validation is the runner's last answer: the directory loses the
        // connection (what the connect endpoint does when the socket closes) before it is sent.
        var runner = new ScriptedSnapshotRunner(host)
        {
            BeforeValidateReply = () => host.Directory.Disconnect(live, "closed"),
        };
        peer.Reply = runner.Reply;

        var sink = new RecordingLaunchSink();
        var local = new RecordingVerificationWorkspace();
        await using var services = SourceLandingDispatchGraph(schema, root.Path, host, sink, local);
        Guid taskId;
        await using (var scope = services.CreateAsyncScope())
        {
            taskId = (await scope.ServiceProvider.GetRequiredService<AgentTaskService>().CreateAsync(
                source.Request, source.Caller, CancellationToken.None)).Id;
        }

        await using (var scope = services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().TickAsync(CancellationToken.None);

        runner.Created.ShouldNotBeNull("the snapshot was created on the runner before it dropped");
        peer.RequestCount(PhoneHomeOperation.VerificationWorkspaceValidate)
            .ShouldBe(1, "dispatch validation never reached a runner that was gone");
        Should.Throw<ServiceUnavailableException>(() => host.Directory.Resolve(host.AllowedRunnerId))
            .Code.ShouldBe(PhoneHomeProblemTypes.Unavailable);

        await using var verify = Context(schema);
        var task = await verify.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == taskId);
        task.RunnerId.ShouldBe(host.AllowedRunnerId);
        task.Status.ShouldBe(AgentTaskStatus.Failed, "the dispatch refuses rather than proceeding");
        task.FailureReason.ShouldNotBeNull().ShouldContain("Phone-home runner is unavailable");
        task.AgentSessionId.ShouldBeNull();
        local.Calls.ShouldBeEmpty("an unavailable runner is never answered from the desktop filesystem");

        sink.Specs.ShouldBeEmpty("no launch was projected");
        peer.Launches.ShouldBeEmpty("no Launch frame reached the runner");
        (await verify.AgentSessions.AsNoTracking().AnyAsync(s => s.RunnerId == host.AllowedRunnerId)).ShouldBeFalse();
        (await verify.VerificationExecutions.AsNoTracking().AnyAsync(e => e.TaskId == taskId)).ShouldBeFalse();
    }

    private static ServiceProvider SourceLandingDispatchGraph(
        IsolatedTestSchema schema, string root, PhoneHomeTestHost host, RecordingLaunchSink sink,
        IVerificationWorkspace? local = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => Context(schema));
        services.AddSingleton<IEventBus, MockEventBus>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Options.Create(new SupervisionSettings()));
        services.AddSingleton(Options.Create(new ChannelBridgeSettings()));
        services.AddSingleton(Options.Create(new DelegationSettings
        {
            MaxConcurrentTasks = 512,
            AllowedRoots = [root],
            DefaultRunnerId = host.AllowedRunnerId,
        }));
        services.AddSingleton(Options.Create(new AgentSessionSettings()));
        services.AddOptions<AgentRegistrySettings>().Configure(s =>
        {
            s.DefaultDefinition = "claude";
            s.Definitions["claude"] = new AgentDefinition { Kind = "ClaudeCode", Exe = "claude.exe" };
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
        // Real git: the lease and the source identity both resolve the seeded repository.
        services.AddSingleton<ILandingGit, LandingGit>();
        services.AddDelegationWorktreeGraph(new GitSettings
        {
            WorktreeBasePath = Path.Combine(root, "desktop-worktrees"),
        });
        services.AddSingleton(Options.Create(new PhoneHomeRunnerSettings
        {
            Enabled = true,
            AllowedRunnerId = host.AllowedRunnerId,
            AllowDelegatedTasks = true,
            HostWorkspaceRoot = root,
            RunnerWorkspace = "/work",
            RunnerRepository = "/work/repos/antiphon",
            CallbackOrigin = "https://antiphon.desktop.codeperf.net",
            SharedSecret = "x",
            ClaudeAuthProbeEnabled = true,
        }));
        services.AddSingleton<PhoneHomeLaunchPolicy>();
        services.AddSingleton<ISessionRunnerDirectory>(host.Directory);
        services.AddSingleton<RemoteWorkspaceService>();
        services.AddSingleton<RemoteWorkspacePreparer>();
        services.TryAddScoped<IRemoteWorkspaceReadinessStore, RemoteWorkspaceReadinessStore>();
        services.TryAddScoped<RemoteWorkspaceReadiness>();
        services.AddScoped<IRemoteWorkspacePreparationStore, RemoteWorkspacePreparationPersistence>();
        services.AddSingleton<IAgentTaskLaunchSink>(sink);
        services.AddScoped<ISourceLandingAdmissionStore, SourceLandingAdmissionStore>();
        services.AddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddScoped<IAdvisoryLocks, EfAdvisoryLocks>();
        services.AddScoped<SourceLandingAdmission>();
        if (local is null)
            services.AddScoped<IVerificationWorkspace, LocalVerificationWorkspace>();
        else
            services.AddSingleton(local);
        services.AddScoped<IVerificationWorkspaceDirectory, VerificationWorkspaceDirectory>();
        services.AddScoped<VerificationExecutionService>();
        services.AddScoped<IVerificationExecutionStore, VerificationExecutionStore>();
        services.AddScoped<ISetBasedWriter, EfSetBasedWriter>();
        services.TryAddScoped<IAgentTaskStore, AgentTaskStore>();
        services.AddScoped<AgentTaskService>();
        services.AddPhase9DispatcherStore();
        services.AddScoped<AgentTaskDispatcher>();
        return services.BuildServiceProvider();
    }

    private sealed record PublishedSource(CreateAgentTaskRequest Request, AgentTaskService.Caller Caller);

    /// <summary>
    /// A confirmed publication of an ordinary Code task, seeded directly: a git repository (the
    /// source identity compares common directories), the source task on its card, a companion card
    /// on the same board and a landing row that satisfies <see cref="AgentTaskLandingState.HasPublication"/>.
    /// The snapshot itself is the runner's, so the landed sha never has to exist on this machine.
    /// </summary>
    private static async Task<PublishedSource> SeedPublishedSourceAsync(IsolatedTestSchema schema, string root)
    {
        var repository = Path.Combine(root, "canonical");
        Directory.CreateDirectory(repository);
        var git = new LandingGit();
        (await git.RunAsync(repository, ["init", "-q"], CancellationToken.None)).Succeeded.ShouldBeTrue("git init");
        var common = await git.CommonDirectoryAsync(repository, CancellationToken.None);
        var sha = "c659" + new string('a', 36);
        var now = DateTime.UtcNow;
        var sourceId = Guid.NewGuid();
        var operationId = Guid.NewGuid();
        await using var db = Context(schema);
        var project = new Project
        {
            Id = Guid.NewGuid(), Name = $"c659-{Guid.NewGuid():N}",
            GitRepositoryUrl = "https://example.test/c659.git", CreatedAt = now, UpdatedAt = now,
        };
        var board = new Board
        {
            Id = Guid.NewGuid(), ProjectId = project.Id, Name = $"c659 {Guid.NewGuid():N}",
            MaxConcurrentSessions = 1, CreatedAt = now, UpdatedAt = now,
        };
        var column = new BoardColumn
        {
            Id = Guid.NewGuid(), BoardId = board.Id, StateKey = "backlog", Name = "Backlog",
            ColumnOrder = 0, CardStatus = CardStatus.Backlog, CreatedAt = now, UpdatedAt = now,
        };
        var cards = Enumerable.Range(1, 2).Select(i => new Card
        {
            Id = Guid.NewGuid(), BoardId = board.Id, BoardColumnId = column.Id, Identifier = $"CARD-965{i}",
            Title = "c659 " + i, Description = "CARD-0659.", CreatedAt = now, UpdatedAt = now,
        }).ToArray();
        db.AddRange(project, board, column);
        db.Cards.AddRange(cards);
        db.AgentTasks.Add(new AgentTask
        {
            Id = sourceId, RootTaskId = sourceId, Title = "landed source", Goal = "code",
            Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Code, AgentKind = AgentKind.ClaudeCode,
            ModelLevel = AgentModelLevel.Frontier, Workspace = WorkspaceMode.Worktree,
            WorkingDirectory = repository, RepoPath = repository, CardId = cards[0].Id,
            Status = AgentTaskStatus.Succeeded, ReplyTo = AgentTaskReplyTo.None,
            CreatedAt = now, ConcurrencyToken = Guid.NewGuid(),
        });
        await db.SaveChangesAsync();
        db.AgentTaskLandings.Add(new AgentTaskLanding
        {
            Id = operationId, TaskId = sourceId, SchemaVersion = 1, Active = false,
            Phase = LandPhase.PublicationConfirmed, Publication = LandPublicationOutcome.Landed,
            CreatedAt = now, UpdatedAt = now,
            RepositoryPath = repository, CommonDirectory = common, WorktreePath = repository, GitDirectory = common,
            SourceFullRef = $"refs/heads/feat/card-task-{sourceId:N}", OriginalSourceSha = sha,
            VerifiedSourceSha = sha, VerificationPassed = true, VerifiedAt = now, SourcePinned = true, TargetPinned = true,
            TargetFullRef = "refs/heads/master", TargetBeforeSha = new string('b', 40),
            DestinationFullRef = "refs/heads/master", RemoteFingerprint = new string('f', 64),
            ObservedRemoteTargetSha = sha, RemoteConfirmedAt = now,
            ConfirmationMethod = "push-endpoint-read-fetch-ancestry",
            RecoveryRefPrefix = $"refs/antiphon/land/{sourceId:N}/{operationId:N}",
        });
        await db.SaveChangesAsync();
        return new PublishedSource(
            new CreateAgentTaskRequest("c659 post-land mutation", Role: AgentTaskRole.Mutation,
                AgentKind: AgentKind.ClaudeCode, Workspace: WorkspaceMode.Worktree, Card: cards[1].Id.ToString("D"),
                SourceLandingOperationId: operationId),
            new AgentTaskService.Caller(null, null, repository));
    }

    private static AppDbContext Context(IsolatedTestSchema schema) =>
        new(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));

    private sealed class TempRoot : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("antiphon-c659-sourcelanding").FullName;

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static PhoneHomeFrame Result(PhoneHomeFrame request, object payload) =>
        new(PhoneHomeFrameKind.Result, request.Epoch, request.RequestId, request.Operation,
            JsonSerializer.SerializeToElement(payload, PhoneHomeFraming.Json));

    /// <summary>
    /// The runner side of a SourceLanding snapshot: verification custody, a signed-in Claude, and
    /// the typed create/validate/inspect operations answered at runner-side POSIX coordinates.
    /// </summary>
    private sealed class ScriptedSnapshotRunner(PhoneHomeTestHost host)
    {
        private const string RunnerRepository = "/work/repos/antiphon";

        public VerificationCreationCoordinates? Created { get; private set; }
        public string? CreatedSha { get; private set; }

        /// <summary>Runs on the peer's loop before a VerificationWorkspaceValidate result is written.</summary>
        public Action? BeforeValidateReply { get; init; }

        public PhoneHomeFrame? Reply(PhoneHomeFrame frame)
        {
            switch (frame.Operation)
            {
                case PhoneHomeOperation.Capabilities:
                    return Result(frame, new RunnerCapabilitiesDto("InboxConhost", "inbox", "test", false,
                        Features: [RunnerCapabilityFeatures.VerificationCustodyV1],
                        VerificationCustodyBackend: VerificationCustodyBackends.LinuxCgroup,
                        RunnerStoreId: host.StoreId));
                case PhoneHomeOperation.ProviderAuth:
                    return Result(frame, new RunnerProviderAuthDto(
                        "claude", true, "claude.ai", "max", DateTimeOffset.UtcNow, null));
                case PhoneHomeOperation.VerificationWorkspaceCreate:
                    var create = frame.Payload!.Value.Deserialize<PhoneHomeVerificationCreateRequest>(PhoneHomeFraming.Json)!;
                    Created = new VerificationCreationCoordinates(RunnerRepository, RunnerRepository + "/.git",
                        "/work/worktrees/" + create.Identifier, RunnerRepository + "/.git/worktrees/" + create.Identifier,
                        create.Branch, Guid.NewGuid());
                    CreatedSha = create.Sha;
                    return Result(frame, new PhoneHomeVerificationCreateResponse(Created, create.Sha));
                case PhoneHomeOperation.VerificationWorkspaceValidate:
                    BeforeValidateReply?.Invoke();
                    return Result(frame, new PhoneHomeVerificationValidateResponse(true, null));
                case PhoneHomeOperation.VerificationWorkspaceInspect:
                    var c = Created!;
                    return Result(frame, new PhoneHomeVerificationInspectResponse(c.CreationId, CreatedSha, c.Branch,
                        c.RepositoryPath, c.WorktreePath, c.WorktreeGitDirectory, CreatedSha, true, true, false));
                default:
                    return null;
            }
        }
    }

    /// <summary>The desktop workspace: records every question and answers none of them.</summary>
    private sealed class RecordingVerificationWorkspace : IVerificationWorkspace
    {
        public List<string> Calls { get; } = [];

        public Task<VerificationWorkspaceCreation> CreateAsync(
            string repositoryPath, string identifier, string landedSha, CancellationToken ct) =>
            Refuse<VerificationWorkspaceCreation>(nameof(CreateAsync) + " " + repositoryPath);

        public Task<VerificationWorkspaceValidation> ValidateAsync(
            VerificationCreationCoordinates coordinates, string landedSha, CancellationToken ct) =>
            Refuse<VerificationWorkspaceValidation>(nameof(ValidateAsync) + " " + coordinates.WorktreePath);

        public Task<VerificationWorkspaceInspection> InspectAsync(string worktreePath, CancellationToken ct) =>
            Refuse<VerificationWorkspaceInspection>(nameof(InspectAsync) + " " + worktreePath);

        public Task<byte[]?> ReadRestorationAsync(
            string commonGitDirectory, Guid sourceOperationId, Guid taskId, CancellationToken ct) =>
            Refuse<byte[]?>(nameof(ReadRestorationAsync) + " " + commonGitDirectory);

        public Task<VerificationWorkspaceRemoval> RemoveAsync(
            VerificationCreationCoordinates coordinates, string expectedSha,
            IReadOnlyList<string> expectedOutputs, CancellationToken ct) =>
            Refuse<VerificationWorkspaceRemoval>(nameof(RemoveAsync) + " " + coordinates.WorktreePath);

        private Task<T> Refuse<T>(string call)
        {
            Calls.Add(call);
            throw new InvalidOperationException("desktop verification workspace asked: " + call);
        }
    }

    private sealed class RecordingLaunchSink : IAgentTaskLaunchSink
    {
        public List<AgentLaunchSpec> Specs { get; } = [];
        public void Enqueue(Guid sessionId, Guid agentId, DateTime acceptedGeneration, AgentLaunchSpec spec) =>
            Specs.Add(spec);
    }

    private static CreateAgentTaskRequest Code(string goal, AgentKind? kind = null) =>
        new(goal + " " + Guid.NewGuid().ToString("N")[..8], Role: AgentTaskRole.Code, AgentKind: kind);

    private static PutRoutingPinRequest Pin(RoutingPinStrength strength, params (AgentKind Kind, AgentModelLevel Level)[] candidates) =>
        new(
            AgentTaskRole.Code,
            Provenance: RoutingPinProvenance.Human,
            Strength: strength,
            Candidates: candidates.Select(c => new RoutingCandidateRequest(c.Kind, c.Level)).ToList(),
            Reason: "c659 pin");

    private static RoutingPinService Pins(AppDbContext db) =>
        new(new RoutingPinStore(db), new EfUnitOfWork(db), TimeProvider.System, NullLogger<RoutingPinService>.Instance);

    private static async Task SeedHoldAsync(AppDbContext db, AgentKind kind, string alias)
    {
        db.ModelAvailabilityHolds.Add(new ModelAvailabilityHold
        {
            Id = Guid.NewGuid(),
            Kind = kind,
            ModelAlias = alias,
            Source = ModelAvailabilitySource.Manual,
            HitAt = DateTime.UtcNow,
            Reason = "c659 hold",
        });
        await db.SaveChangesAsync();
    }

    /// <summary>The kit's service plus the real pin/walk/availability services.</summary>
    internal static AgentTaskService RoutedService(DefaultRunnerKit kit, AppDbContext db)
    {
        var settings = Options.Create(kit.Settings);
        var availability = new ModelAvailability(new Antiphon.Server.Infrastructure.Data.ModelAvailabilityStore(db), TimeProvider.System, NullLogger<ModelAvailability>.Instance);
        return new AgentTaskService(
            new AgentTaskStore(db),
            new DelegationWorkspaceResolver(NullLogger<DelegationWorkspaceResolver>.Instance),
            settings,
            new MockEventBus(),
            new RecordingSessionStopper(),
            TimeProvider.System,
            NullLogger<AgentTaskService>.Instance,
            modelAvailability: availability,
            routingPins: Pins(db),
            complexityRouting: new ComplexityRoutingService(new ComplexityChainStore(db, new EfUnitOfWork(db)), settings, TimeProvider.System, availability),
            phoneHome: new PhoneHomeLaunchPolicy(Options.Create(kit.PhoneHome)),
            runners: kit.Directory);
    }
}