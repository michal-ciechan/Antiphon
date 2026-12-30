using Antiphon.Server.Composition;
using System.Data.Common;
using System.Reflection;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

internal static class RemoteWorkspacePreparerFixture
{
    internal static PhoneHomeFrame MirrorResult(PhoneHomeFrame request, string path) =>
        new(PhoneHomeFrameKind.Result, request.Epoch, request.RequestId, request.Operation,
            JsonSerializer.SerializeToElement(new PhoneHomeWorkspaceMirrorResponse(path), PhoneHomeFraming.Json));

    internal sealed class Rig : IAsyncDisposable
    {
        private readonly List<IServiceScope> _scopes = [];
        private Action<DelegationSettings>? _tweak;
        private bool _recovered;
        private bool _ownsTransport = true;
        private Action<IServiceCollection>? _configure;
        private Action<PhoneHomeRunnerSettings>? _runnerSettings;

        public IsolatedTestSchema Schema { get; private set; } = null!;
        public PhoneHomeTestHost Host { get; private set; } = null!;
        public PhoneHomeScriptedPeer Peer { get; private set; } = null!;
        public PhoneHomeLiveConnection Live { get; private set; } = null!;
        public FakeTimeProvider Clock { get; private set; } =
            new(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        public ServiceProvider Provider { get; private set; } = null!;
        public RecordingLaunchSink Sink { get; } = new();
        public string WorkspacePath { get; private set; } = "";
        private string? _worktreeBase;
        private int _disposed;
        public string RunnerId => Host.AllowedRunnerId;

        /// <summary>How long a wait goes on for something that never comes. Far above any busy host, it only names the cause.</summary>
        public TimeSpan LostFrameBound { get; set; } = TimeSpan.FromMinutes(2);
        public DateTime Now => Clock.GetUtcNow().UtcDateTime;
        public RemoteWorkspacePreparer Preparer => Provider.GetRequiredService<RemoteWorkspacePreparer>();

        /// <summary>CARD-0672: the repository mutation lease every dispatch in this rig sees.</summary>
        public HoldableLease Lease { get; } = new();
        public RepositoryLeaseWaiters Waiters => Provider.GetRequiredService<RepositoryLeaseWaiters>();

        public static async Task<Rig> StartAsync(
            Action<DelegationSettings>? tweak = null, bool recovered = true, int capacity = 1,
            Action<IServiceCollection>? configure = null, RunnerCapabilitiesDto? capabilities = null,
            Action<PhoneHomeRunnerSettings>? runnerSettings = null,
            RefOnlyDispatchFixture.SharedTransport? transport = null,
            Action<IServiceCollection>? configureHost = null)
        {
            var rig = new Rig { _tweak = tweak, _recovered = recovered, _configure = configure, _runnerSettings = runnerSettings };
            try
            {
            rig.WorkspacePath = Directory.CreateTempSubdirectory("antiphon-remote-prep-ws").FullName;
            if (transport is not null) rig.Clock = transport.Clock;
            rig._ownsTransport = transport is null;
            rig.Schema = await TestDbFixture.CreateIsolatedSchemaAsync();
            // CARD-1960: configureHost registers on the phone-home web host (its routes), not the rig's provider.
            rig.Host = transport?.Host ?? await PhoneHomeTestHost.StartAsync(rig.Clock,
                configureServices: configureHost, configureRunnerSettings: runnerSettings);
            if (transport is null) rig.Host.Capacity = capacity;
            rig.Peer = transport?.Peer ?? await rig.Host.ConnectPeerAsync(capabilities: capabilities);
            rig.Live = transport?.Live ?? await rig.Host.WaitLiveAsync(runnerId: rig.RunnerId);
            if (recovered)
                rig.Host.Directory.MarkRecovered(rig.Live);
            rig.Provider = rig.BuildProvider();
            return rig;
            }
            catch
            {
                await rig.DisposeAsync();
                throw;
            }
        }

        public AppDbContext NewDb() =>
            new(TestDbFixture.CreateDbContextOptions(Schema.ConnectionString));

        /// <summary>One tick on a fresh scope, as the hosted service resolves one per tick.</summary>
        public Task<AgentTaskDispatcher.TickResult> TickAsync()
        {
            var scope = Provider.CreateScope();
            _scopes.Add(scope);
            return scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().TickAsync(CancellationToken.None);
        }

        /// <summary>
        /// Moves the shared fake clock. The runner's lease is on the same clock, so the heartbeat
        /// is renewed with it: this test is about the mirror budget, not lease expiry.
        /// A request timer is armed after its frame is written. Moving the clock first leaves that
        /// timer waiting out a budget that never arrives. Nothing in flight, or a timeout this
        /// move cannot reach, advances at once.
        /// </summary>
        public async Task AdvanceAsync(TimeSpan by)
        {
            await WaitUntilAdvanceCanFireInFlightAsync(by);
            Clock.Advance(by);
            Live.NoteHeartbeat(Clock.GetUtcNow());
            if (_recovered)
                Host.Directory.MarkRecovered(Live);
        }

        /// <summary>
        /// Polls until every in-flight request whose timeout this advance would spend has its
        /// timer armed, or until those requests finish. An auto-reply drops <see cref="PhoneHomeLiveConnection.InFlight"/>
        /// and cancels the timer, which ends the wait.
        /// </summary>
        private async Task WaitUntilAdvanceCanFireInFlightAsync(TimeSpan by)
        {
            var started = DateTime.UtcNow;
            while (Live.InFlight > 0)
            {
                if (DateTime.UtcNow - started > LostFrameBound)
                    throw new TimeoutException($"{Live.InFlight} request(s) in flight, and no timer of a whole request budget to advance by {by}.");
                var budgets = InFlightBudgets();
                if (budgets.Count == 0)
                {
                    await Task.Delay(5);
                    continue;
                }

                var firing = new Dictionary<long, int>();
                foreach (var budget in budgets)
                {
                    if (budget > by)
                        continue;
                    firing[budget.Ticks] = firing.GetValueOrDefault(budget.Ticks) + 1;
                }

                if (firing.Count == 0 || FiringTimersArmed(firing))
                    return;

                await Task.Delay(5);
            }
        }

        private List<TimeSpan> InFlightBudgets()
        {
            var dictionary = WaitersField.GetValue(Live)
                ?? throw new InvalidOperationException("PhoneHomeLiveConnection waiters are missing.");
            var values = (System.Collections.IEnumerable)dictionary.GetType().GetProperty("Values")!.GetValue(dictionary)!;
            var budgets = new List<TimeSpan>();
            foreach (var value in values)
            {
                var operation = (PhoneHomeOperation)value!.GetType().GetProperty("Operation")!.GetValue(value)!;
                budgets.Add(PhoneHomeLiveConnection.RequestTimeoutFor(operation));
            }

            return budgets;
        }

        private bool FiringTimersArmed(Dictionary<long, int> firing)
        {
            var waiters = (System.Collections.IEnumerable)FakeWaitersField.GetValue(Clock)!;
            lock (waiters)
            {
                var now = ((DateTimeOffset)FakeNowField.GetValue(Clock)!).Ticks;
                var seen = new Dictionary<long, int>();
                foreach (var waiter in waiters)
                {
                    var wake = (long)waiter.GetType().GetProperty("WakeupTime")!.GetValue(waiter)!;
                    var remaining = wake - now;
                    foreach (var budget in firing.Keys)
                    {
                        if (remaining >= budget - TimeSpan.FromSeconds(2).Ticks
                            && remaining <= budget + TimeSpan.FromSeconds(2).Ticks)
                            seen[budget] = seen.GetValueOrDefault(budget) + 1;
                    }
                }

                foreach (var (budget, needed) in firing)
                {
                    if (seen.GetValueOrDefault(budget) < needed)
                        return false;
                }
            }

            return true;
        }

        private static readonly FieldInfo WaitersField =
            typeof(PhoneHomeLiveConnection).GetField("_waiters", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("PhoneHomeLiveConnection no longer exposes _waiters.");

        private static readonly FieldInfo FakeWaitersField =
            typeof(FakeTimeProvider).GetField("Waiters", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("FakeTimeProvider no longer exposes Waiters.");

        private static readonly FieldInfo FakeNowField =
            typeof(FakeTimeProvider).GetField("_now", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("FakeTimeProvider no longer exposes its clock.");

        /// <summary>
        /// Waits until the request frame is there. A caller that has not awaited its tick passes the
        /// tick so a missing frame can name it. On a cold process under load the first request took
        /// up to 6.8 s (Debug c4b4ad81); <see cref="LostFrameBound"/> only ends the wait for a lost frame.
        /// </summary>
        public async Task<PhoneHomeFrame> WaitForRequestsAsync(PhoneHomeOperation operation, int count,
            TimeSpan? within = null, Task? tick = null)
        {
            var started = DateTime.UtcNow;
            var deadline = started + (within ?? LostFrameBound);
            while (DateTime.UtcNow < deadline)
            {
                if (Peer.RequestCount(operation) >= count)
                {
                    return Peer.Incoming.ToArray()
                        .Where(f => f.Kind == PhoneHomeFrameKind.Request && f.Operation == operation)
                        .ElementAt(count - 1);
                }

                await Task.Delay(20);
            }

            var tickState = tick is null ? "" : $" Tick {tick.Status}.";
            throw new TimeoutException(
                $"Expected {count} {operation} request(s); saw {Peer.RequestCount(operation)} after {(DateTime.UtcNow - started).TotalSeconds:F1}s.{tickState}");
        }

        public async Task SeedOccupantAsync(SessionStatus status)
        {
            var now = Now;
            await using var db = NewDb();
            db.AgentSessions.Add(new AgentSession
            {
                Id = Guid.NewGuid(),
                DefinitionName = "grok",
                AgentKind = AgentKind.Grok,
                Status = status,
                Cwd = WorkspacePath,
                Cols = 80,
                Rows = 24,
                CreatedAt = now,
                StartedAt = now,
                LastSeenAt = now,
                EndedAt = status is SessionStatus.Failed or SessionStatus.Stopped ? now : null,
                RunnerId = RunnerId,
                RunnerStoreId = Host.StoreId,
                RunnerCwd = "/work",
            });
            await db.SaveChangesAsync();
        }

        public async Task<Guid> SeedAsync(Action<AgentTask>? tweak = null)
        {
            var now = Now;
            var id = Guid.NewGuid();
            await using var db = NewDb();
            // CARD-0672: RepoPath makes the claim consult the rig's lease, as production does.
            var task = new AgentTask
            {
                Id = id, RootTaskId = id, Title = "remote task", Goal = "reply",
                Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Custom, AgentKind = AgentKind.Grok,
                ModelLevel = AgentModelLevel.Frontier, Workspace = WorkspaceMode.Worktree,
                WorkingDirectory = WorkspacePath, RepoPath = WorkspacePath, WorktreePath = WorkspacePath,
                WorktreeBranch = RemoteWorkspaceService.OwnedBranch(id),
                RunnerId = RunnerId, Status = AgentTaskStatus.Queued,
                ReplyTo = AgentTaskReplyTo.None, CreatedAt = now, ConcurrencyToken = Guid.NewGuid(),
            };
            tweak?.Invoke(task);
            db.AgentTasks.Add(task);
            await db.SaveChangesAsync();
            return id;
        }

        /// <summary>A settled Worktree task a repair or a verification snapshot can name.</summary>
        public async Task<Guid> SeedOwnerAsync()
        {
            var id = Guid.NewGuid();
            await using var db = NewDb();
            db.AgentTasks.Add(new AgentTask
            {
                Id = id, RootTaskId = id, Title = "owner", Goal = "owner", Role = AgentTaskRole.Code,
                Workspace = WorkspaceMode.Worktree, WorkingDirectory = WorkspacePath, RepoPath = WorkspacePath,
                WorktreeBranch = RemoteWorkspaceService.OwnedBranch(id), Status = AgentTaskStatus.Succeeded,
                ReplyTo = AgentTaskReplyTo.None, CreatedAt = Now, CompletedAt = Now,
            });
            await db.SaveChangesAsync();
            return id;
        }

        public async Task<Guid> SeedLandingAsync(Guid ownerId)
        {
            var id = Guid.NewGuid();
            await using var db = NewDb();
            db.AgentTaskLandings.Add(new AgentTaskLanding
            {
                Id = id, TaskId = ownerId, CreatedAt = Now, UpdatedAt = Now,
            });
            await db.SaveChangesAsync();
            return id;
        }

        public async Task<AgentTask> ReadTaskAsync(Guid id)
        {
            await using var db = NewDb();
            return await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == id);
        }

        public async Task<List<AgentTaskEvent>> EventsAsync(Guid id, AgentTaskEventType type)
        {
            await using var db = NewDb();
            return await db.AgentTaskEvents.AsNoTracking()
                .Where(e => e.AgentTaskId == id && e.Type == type)
                .OrderBy(e => e.At).ThenBy(e => e.Id)
                .ToListAsync();
        }

        /// <summary>
        /// Authorizes a replacement store the way a cleared retirement does, then reconnects.
        /// The previous preparation row is left untouched.
        /// </summary>
        public async Task<Guid> ReplaceRunnerStoreAsync()
        {
            Host.Directory.Disconnect(Live, "store-replaced");
            await Peer.DisposeAsync();
            Clock.Advance(TimeSpan.FromSeconds(91));
            var now = Clock.GetUtcNow();
            Host.Directory.ApplyState(RunnerId, new RunnerState(
                true, now, "retire-for-store", null, false, null, now, "store-replaced"));
            Host.Directory.ApplyState(RunnerId, new RunnerState(
                false, null, null, null, false, null, null, null));
            var store = Guid.NewGuid();
            Peer = await Host.ConnectPeerAsync(bootId: Guid.NewGuid(), storeId: store);
            Peer.SilentFor(PhoneHomeOperation.WorkspaceMirror);
            Live = await Host.WaitLiveAsync();
            Host.Directory.MarkRecovered(Live);
            return store;
        }

        /// <summary>Drops the whole provider (registry included) and builds a new one.</summary>
        public async Task RestartAsync()
        {
            foreach (var scope in _scopes)
                scope.Dispose();
            _scopes.Clear();
            await Provider.DisposeAsync();
            Provider = BuildProvider();
        }

        private ServiceProvider BuildProvider()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<AppDbContext>(o => o.UseNpgsql(Schema.ConnectionString, n =>
            {
                n.MigrationsAssembly(AppDbContext.MigrationsAssembly);
                n.SetPostgresVersion(16, 0);
            }));
            services.AddSingleton<IEventBus, MockEventBus>();
            services.AddSingleton<TimeProvider>(Clock);
            services.AddSingleton(Options.Create(new SupervisionSettings()));
            services.AddSingleton(Options.Create(new ChannelBridgeSettings()));
            var delegation = new DelegationSettings { MaxConcurrentTasks = 512, AllowedRoots = ["C:\\", "/"] };
            _tweak?.Invoke(delegation);
            services.AddSingleton(Options.Create(delegation));
            services.AddSingleton(Options.Create(new AgentSessionSettings()));
            services.AddOptions<AgentRegistrySettings>().Configure(s =>
            {
                s.DefaultDefinition = "grok";
                s.GrokCredentialProbeEnabled = false;
                s.Definitions["grok"] = new AgentDefinition
                {
                    Kind = "Grok", Exe = "grok.exe", ArgsTemplate = ["--always-approve", "--no-alt-screen"],
                };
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
            _worktreeBase = Path.Combine(Path.GetTempPath(), $"antiphon-remote-prep-{Guid.NewGuid():N}");
            services.AddDelegationWorktreeGraph(new GitSettings
            {
                WorktreeBasePath = _worktreeBase,
            });
            services.AddSingleton<IRepositoryMutationLease>(Lease);
            var runnerSettings = new PhoneHomeRunnerSettings
            {
                Enabled = true, AllowedRunnerId = Host.AllowedRunnerId, AllowDelegatedTasks = true,
                HostWorkspaceRoot = @"C:\src\Antiphon", CallbackOrigin = "https://antiphon.desktop.codeperf.net",
                SharedSecret = "x", ClaudeAuthProbeEnabled = false,
            };
            _runnerSettings?.Invoke(runnerSettings);
            services.AddSingleton(Options.Create(runnerSettings));
            services.AddSingleton<PhoneHomeLaunchPolicy>();
            services.AddSingleton<ISessionRunnerDirectory>(Host.Directory);
            services.AddSingleton<ILandingGit, PushOnlyGit>();
            services.AddScoped<RemoteWorkspaceService>();
            services.AddScoped<IWorkspaceSlotReleaseStore, WorkspaceSlotReleaseStore>();
            services.AddSingleton<RemoteWorkspacePreparer>();
            services.TryAddScoped<IRemoteWorkspaceReadinessStore, RemoteWorkspaceReadinessStore>();
            services.TryAddScoped<RemoteWorkspaceReadiness>();
            services.AddScoped<IRemoteWorkspacePreparationStore, RemoteWorkspacePreparationPersistence>();
            services.AddScoped<IUnitOfWork, EfUnitOfWork>();
            services.AddSingleton<IAgentTaskLaunchSink>(Sink);
            services.TryAddScoped<IAgentTaskStore, AgentTaskStore>();
            services.AddScoped<AgentTaskService>();
            services.AddPhase9DispatcherStore();
            services.AddScoped<AgentTaskDispatcher>();
            _configure?.Invoke(services);
            return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            foreach (var scope in _scopes)
                scope.Dispose();
            if (Provider is not null)
                await Provider.DisposeAsync();
            if (_ownsTransport)
            {
                if (Peer is not null)
                    await Peer.DisposeAsync();
                if (Host is not null)
                    await Host.DisposeAsync();
            }
            if (Schema is not null)
                await Schema.DisposeAsync();
            TryDeleteOwned(WorkspacePath, "antiphon-remote-prep-ws");
            if (_worktreeBase is not null)
                TryDeleteOwned(_worktreeBase, "antiphon-remote-prep-");
        }

        private static void TryDeleteOwned(string path, string prefix)
        {
            if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
                return;
            var full = Path.GetFullPath(path);
            var temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
            var name = Path.GetFileName(full);
            if (!string.Equals(Path.GetDirectoryName(full), temp, StringComparison.Ordinal)
                || !name.StartsWith(prefix, StringComparison.Ordinal))
                return;
            ReadOnlyDirectory.Delete(full);
        }
    }

    internal sealed class RecordingLaunchSink : IAgentTaskLaunchSink
    {
        public List<AgentLaunchSpec> Specs { get; } = [];
        public void Enqueue(Guid sessionId, Guid agentId, DateTime acceptedGeneration, AgentLaunchSpec spec) =>
            Specs.Add(spec);
    }

    /// <summary>
    /// CARD-0672: a lease a test holds on behalf of a running land. While held, every acquire is
    /// refused and the owner reads as a Known <c>land</c> holder, as the real lease reports one.
    /// </summary>
    internal sealed class HoldableLease : IRepositoryMutationLease
    {
        public bool Held { get; set; }
        public Guid HolderTaskId { get; } = Guid.NewGuid();
        public DateTimeOffset AcquiredAt { get; } = DateTimeOffset.FromUnixTimeSeconds(1_790_000_000);

        public Task<RepositoryLease?> TryAcquireAsync(string repository, RepositoryLeaseOwnerTag owner, CancellationToken ct) =>
            Task.FromResult(Held ? null : (RepositoryLease?)new TrivialLease(repository));

        public bool Owns(RepositoryLease lease, string commonDirectory) => lease is TrivialLease;

        public Task<RepositoryLeaseOwner?> FindOwnerAsync(string repository, CancellationToken ct) =>
            Task.FromResult<RepositoryLeaseOwner?>(Held
                ? new RepositoryLeaseOwner(RepositoryLeaseOwnerState.Known, HolderTaskId, RepositoryLeasePurposes.Land,
                    Guid.NewGuid(), AcquiredAt)
                : RepositoryLeaseOwner.Unknown);

        private sealed class TrivialLease(string repository) : RepositoryLease
        {
            public override string CommonDirectory { get; } = Path.GetFullPath(repository);
            public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    internal sealed class PushOnlyGit : ILandingGit
    {
        private readonly object _sync = new();
        private int _inPush;
        private int _maxConcurrent;
        private int _pushOrdinal;

        public TaskCompletionSource? HoldFirstPush { get; set; }
        public TaskCompletionSource? HoldSecondPush { get; set; }
        public int MaxConcurrentPushes { get { lock (_sync) return _maxConcurrent; } }
        public List<RecordedPush> Pushes { get; } = [];
        /// <summary>CARD-2140 S3b-1: runs before a fetch is answered (the direct slot branch compare-and-swap).</summary>
        public Func<Task>? BeforeFetch { get; set; }
        /// <summary>Review 84f428f4 D-1: answers a non-push command first when it returns a result (a diverged or deleted branch).</summary>
        public Func<IReadOnlyList<string>, LandingGitResult?>? Answer { get; set; }

        public sealed record RecordedPush(IReadOnlyList<string> Arguments, LandingGitRunOptions Options);

        public async Task<LandingGitResult> RunAsync(string repository, IReadOnlyList<string> arguments, CancellationToken ct)
        {
            if (arguments[0] == "push")
                throw new NotSupportedException("push must carry run options");
            if (arguments[0] == "fetch" && BeforeFetch is { } beforeFetch)
                await beforeFetch();
            if (Answer?.Invoke(arguments) is { } answered)
                return answered;
            return arguments[0] switch
            {
                // CARD-2140 S3b-1: the direct slot compare-and-swap fetches the origin tip, which rev-parse answers as the
                // same 40 ones as the canonical branch, so the canonical ref is already there.
                "fetch" => new LandingGitResult(0, "", ""),
                "rev-parse" => new LandingGitResult(0, new string('1', 40), ""),
                "remote" => new LandingGitResult(0, "https://github.com/michal-ciechan/Antiphon.git", ""),
                _ => throw new NotSupportedException(arguments[0]),
            };
        }

        public async Task<LandingGitResult> RunAsync(
            string repository, IReadOnlyList<string> arguments, LandingGitRunOptions options, CancellationToken ct)
        {
            if (arguments[0] != "push")
                return await RunAsync(repository, arguments, ct);

            int ordinal;
            lock (_sync)
            {
                Pushes.Add(new RecordedPush(arguments.ToArray(), options));
                _inPush++;
                if (_inPush > _maxConcurrent)
                    _maxConcurrent = _inPush;
                ordinal = _pushOrdinal++;
            }

            try
            {
                if (HoldFirstPush is not null && ordinal == 0)
                    await HoldFirstPush.Task.WaitAsync(ct);
                if (HoldSecondPush is not null && ordinal == 1)
                    await HoldSecondPush.Task.WaitAsync(ct);
            }
            finally
            {
                lock (_sync)
                    _inPush--;
            }

            return new LandingGitResult(0, "", "");
        }
        public Task<LandingGitResult> RunOwnedAsync(string repository, IReadOnlyList<string> arguments, Func<int, long, CancellationToken, Task> started, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool?> IsProcessAliveAsync(int processId, long startTicks, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> CanonicalDirectoryAsync(string path, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> CommonDirectoryAsync(string repository, CancellationToken ct) =>
            Task.FromResult(Path.GetFullPath(repository));
        public Task<bool> HasActiveSequencerAsync(string repository, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<LandingRegistration>> RegistrationsAsync(string repository, CancellationToken ct) => throw new NotSupportedException();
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