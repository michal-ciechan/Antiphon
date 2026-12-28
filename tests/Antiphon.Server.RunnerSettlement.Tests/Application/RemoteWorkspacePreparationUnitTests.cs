using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

using static Antiphon.Tests.Application.RemoteWorkspacePreparerFixture;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class RemoteWorkspacePreparationUnitTests
{
    private static readonly TimeSpan TickBound = TimeSpan.FromSeconds(15);

    [Test]
    public Task A_mirror_request_carries_the_desktop_origin_and_a_legacy_runner_failure_names_the_missing_feature() =>
        A_mirror_request_carries_the_desktop_origin_and_a_legacy_runner_failure_names_the_missing_featureCase();

    internal static async Task A_mirror_request_carries_the_desktop_origin_and_a_legacy_runner_failure_names_the_missing_featureCase()
    {
        await using var rig = await PreparationWorld.StartAsync();
        rig.Peer.SilentFor(PhoneHomeOperation.WorkspaceMirror);
        var taskId = rig.Seed();
        rig.Preparer.TryBegin(taskId).ShouldBeTrue();
        var request = await rig.WaitForRequestsAsync(PhoneHomeOperation.WorkspaceMirror);
        var mirror = request.Payload?.Deserialize<PhoneHomeWorkspaceMirrorRequest>(PhoneHomeFraming.Json);
        mirror.ShouldNotBeNull();
        mirror.Repository.ShouldBe("https://github.com/michal-ciechan/antiphon.git");
        await rig.Peer.EmitAsync(new PhoneHomeFrame(PhoneHomeFrameKind.Error, request.Epoch,
            request.RequestId, request.Operation, ErrorCode: PhoneHomeProblemTypes.UnsupportedTarget,
            ErrorDetail: "legacy primary checkout", StatusCode: 409));
        await rig.Preparer.WhenIdleAsync().WaitAsync(TickBound);
        var task = rig.ReadTask(taskId);
        task.Status.ShouldBe(AgentTaskStatus.Queued);
        task.RemotePrepFailures.ShouldBe(1);
        task.DispatchNotBeforeAt.ShouldNotBeNull();
        var warning = rig.Events.Snapshot().Single(entry => entry.Type == AgentTaskEventType.Warning).Detail;
        warning.ShouldContain("workspaceRepositoryV1");
        warning.ShouldContain("mirrors only its primary repository");
    }

    [Test]
    public Task C1076_prep_push_carries_the_task_tag_and_the_configured_budget() =>
        C1076_prep_push_carries_the_task_tag_and_the_configured_budgetCase();

    internal static async Task C1076_prep_push_carries_the_task_tag_and_the_configured_budgetCase()
    {
        await using var rig = await PreparationWorld.StartAsync(s => s.RemotePrepPushBudgetMinutes = 7);
        rig.Peer.SilentFor(PhoneHomeOperation.WorkspaceMirror);
        var taskId = rig.Seed();
        var mirror = "/work/worktrees/" + RemoteWorkspaceService.MirrorName(taskId);

        rig.Preparer.TryBegin(taskId).ShouldBeTrue();
        var git = rig.Git;
        var request = await rig.WaitForRequestsAsync(PhoneHomeOperation.WorkspaceMirror);
        var push = git.Pushes.ShouldHaveSingleItem();
        push.Options.Budget.ShouldBe(TimeSpan.FromMinutes(7));
        push.Options.Child.ShouldBe(new RepositoryChildTag(taskId, RepositoryChildPurposes.RemotePrepPush));
        push.Arguments.ShouldBe(new[] { "push", "origin", RemoteWorkspaceService.OwnedBranch(taskId) });

        await rig.Peer.EmitAsync(MirrorResult(request, mirror));
        await rig.Preparer.WhenIdleAsync().WaitAsync(TickBound);
        rig.ReadTask(taskId).RemoteWorktreePath.ShouldBe(mirror);
    }

    private sealed class PreparationWorld(
        PhoneHomeTestHost host, PhoneHomeScriptedPeer peer, ServiceProvider provider,
        InMemoryRows<AgentTask> tasks, InMemoryRows<AgentTaskEvent> events) : IAsyncDisposable
    {
        public PhoneHomeScriptedPeer Peer => peer;
        public InMemoryRows<AgentTaskEvent> Events => events;
        public PushOnlyGit Git => provider.GetRequiredService<PushOnlyGit>();
        public RemoteWorkspacePreparer Preparer => provider.GetRequiredService<RemoteWorkspacePreparer>();

        public static async Task<PreparationWorld> StartAsync(Action<DelegationSettings>? configure = null)
        {
            var clock = new FakeTimeProvider();
            var settings = new DelegationSettings();
            configure?.Invoke(settings);
            var db = new InMemoryDatabase();
            var tasks = db.Table(new InMemoryRows<AgentTask>(task => task.Id), task => task.Id);
            var events = db.Table(new InMemoryRows<AgentTaskEvent>(entry => entry.Id), entry => entry.Id);
            var host = await PhoneHomeTestHost.StartAsync(clock);
            PhoneHomeScriptedPeer? peer = null;
            try
            {
                peer = await host.ConnectPeerAsync();
                host.Directory.MarkRecovered(await host.WaitLiveAsync(runnerId: host.AllowedRunnerId));
                var provider = new ServiceCollection()
                    .AddLogging()
                    .AddSingleton<TimeProvider>(clock)
                    .AddSingleton<ISessionRunnerDirectory>(host.Directory)
                    .AddSingleton(Options.Create(settings))
                    .AddSingleton<IEventBus, MockEventBus>()
                    .AddSingleton<PushOnlyGit>()
                    .AddSingleton<ILandingGit>(sp => sp.GetRequiredService<PushOnlyGit>())
                    .AddScoped<RemoteWorkspaceService>()
                    .AddScoped(_ => db.OpenUnitOfWork())
                    .AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<InMemoryUnitOfWork>())
                    .AddScoped<IRemoteWorkspacePreparationStore>(sp =>
                        new Store(tasks, events, sp.GetRequiredService<InMemoryUnitOfWork>(), host.Directory))
                    .AddSingleton<RemoteWorkspacePreparer>()
                    .BuildServiceProvider();
                return new PreparationWorld(host, peer, provider, tasks, events);
            }
            catch
            {
                await using var ownedHost = host;
                if (peer is not null)
                    await peer.DisposeAsync();
                throw;
            }
        }

        public Guid Seed()
        {
            var id = Guid.NewGuid();
            tasks.Insert(new AgentTask
            {
                Id = id, RootTaskId = id, Status = AgentTaskStatus.Queued, Attempt = 1,
                RunnerId = host.AllowedRunnerId, WorktreePath = Path.GetTempPath(),
                WorktreeBranch = RemoteWorkspaceService.OwnedBranch(id),
            });
            return id;
        }

        public AgentTask ReadTask(Guid id) => tasks.FirstOrDefault(task => task.Id == id)!;

        public async Task<PhoneHomeFrame> WaitForRequestsAsync(PhoneHomeOperation operation)
        {
            using var timeout = new CancellationTokenSource(TickBound);
            while (peer.RequestCount(operation) == 0)
                await Task.Delay(20, timeout.Token);
            return peer.Incoming.Single(frame => frame.Kind == PhoneHomeFrameKind.Request && frame.Operation == operation);
        }

        public async ValueTask DisposeAsync()
        {
            await using var ownedHost = host;
            await using var ownedPeer = peer;
            await provider.DisposeAsync();
        }
    }

    private sealed class Store : IRemoteWorkspacePreparationStore
    {
        private readonly InMemoryRows<AgentTask> _tasks;
        private readonly ISessionRunnerDirectory _runners;
        private readonly List<AgentTaskEvent> _pending = [];

        public Store(InMemoryRows<AgentTask> tasks, InMemoryRows<AgentTaskEvent> events, InMemoryUnitOfWork unit,
            ISessionRunnerDirectory runners)
        {
            _tasks = tasks;
            _runners = runners;
            unit.Participate(() =>
            {
                foreach (var entry in _pending)
                    events.Insert(entry);
                _pending.Clear();
            }, _pending.Clear);
        }

        public Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct) =>
            Task.FromResult(_tasks.FirstOrDefault(task => task.Id == taskId));

        public Task<MirrorBindingExpectation?> BeginMirrorPreparationAsync(
            AgentTask task, string sha, string repository, CancellationToken ct)
        {
            var runnerStoreId = _runners.GetLiveStoreId(task.RunnerId)
                ?? throw new InvalidOperationException("The scripted runner has no connected store.");
            return Task.FromResult<MirrorBindingExpectation?>(new MirrorBindingExpectation(
                task.Id, task.Attempt, Guid.NewGuid(), task.RunnerId!, runnerStoreId.ToString("D"), repository,
                "refs/heads/" + task.WorktreeBranch, sha));
        }

        public Task<WorkspaceSlotDecision> ResolveSlotDecisionAsync(
            AgentTask task, MirrorBindingExpectation? expectation, DateTime at, CancellationToken ct) =>
            Task.FromResult(new WorkspaceSlotDecision(false, "ineligible"));

        public Task<bool> CaptureMirrorBindingAsync(
            CompletedCardWorkspaceBinding binding, CancellationToken ct, string? slotId, int? slotGeneration) =>
            throw new NotSupportedException();

        public Task<bool> RecordPathAsync(Guid taskId, int attempt, string? runnerId, string? path,
            CancellationToken ct, string? slotId, int? slotGeneration, Guid? preparationId) =>
            Task.FromResult(_tasks.UpdateWhere(task => task.Id == taskId && task.Attempt == attempt && task.RunnerId == runnerId,
                task => task.RemoteWorktreePath = path) == 1);

        public Task PublishReadyAsync(Guid taskId, int attempt, string? runnerId, IEventBus events, ILogger logger,
            CancellationToken ct) => Task.CompletedTask;

        public void RecordSlotDecisionCleared(Guid taskId, MirrorBindingExpectation expectation,
            WorkspaceSlotDecision decision, string refusal, DateTime now) => throw new NotSupportedException();

        public void AddEvent(AgentTaskEvent entry) => _pending.Add(entry);

        public Task IncrementFailureAsync(Guid taskId, DateTime notBefore, CancellationToken ct)
        {
            _tasks.UpdateWhere(task => task.Id == taskId, task =>
            {
                task.RemotePrepFailures++;
                task.DispatchNotBeforeAt = notBefore;
            });
            return Task.CompletedTask;
        }
    }
}
