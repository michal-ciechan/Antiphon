using System.Collections.Concurrent;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2781. A stopped conversation lives on the runner that recorded it. When the agent now
/// launches on another runner, no start may pair that session's runner with the new runner's
/// settings. Two configured runners and the desktop, the production start path and
/// <see cref="RoutingSessionRunnerClient"/>; the runner clients record what each launch carried.
/// </summary>
[Category("Integration")]
public sealed partial class ResumeAfterRunnerMoveTests
{
    private const string A = "runner-a";
    private const string B = "runner-b";
    private const string Desktop = "desktop";
    private const string RunnerChanged = "standing_resume_runner_changed";

    public static IEnumerable<(bool Pinned, string From, string To, string Entry)> Moves()
    {
        foreach (var pinned in new[] { false, true })
            foreach (var (from, to) in new[] { (A, B), (Desktop, B), (A, Desktop) })
                foreach (var entry in new[] { "start", "retry", "select" })
                    yield return (pinned, from, to, entry);
    }

    [Test]
    [MethodDataSource(nameof(Moves))]
    public async Task A_moved_agent_is_never_resumed_on_the_old_runner_with_the_new_settings(
        bool pinned, string from, string to, string entry)
    {
        await using var w = await World.CreateAsync(pinned, recorded: from, current: to);

        var refusal = await w.TryStartAsync(entry switch
        {
            "retry" => new(RetryContinuity: true),
            "select" => new(ResumeSessionId: w.SessionId),
            _ => new(),
        });

        w.Launches.ShouldBeEmpty();
        var conflict = refusal.ShouldBeOfType<ConflictException>();
        conflict.Code.ShouldBe(entry == "select" ? RunnerChanged : StandingContinuityState.HeldCode);
        conflict.Message.ShouldBe(Guidance(w.SessionId, from, to, earlier: false));
        await using var db = w.Db();
        var session = await db.AgentSessions.SingleAsync();
        session.Status.ShouldBe(SessionStatus.Stopped);
        session.RunnerId.ShouldBe(from == Desktop ? null : from);
        (await db.Agents.SingleAsync()).PersistentSessionId.ShouldBe(w.SessionId.ToString("D"));
        var state = await db.AgentSupervisionStates.SingleOrDefaultAsync();
        if (entry == "select")
            (state?.ContinuityHeldAt).ShouldBeNull("a refused selection places no hold");
        else
        {
            state!.ContinuityReason.ShouldBe(StandingContinuityReason.TargetIncompatible);
            state.ContinuitySessionId.ShouldBe(w.SessionId);
            state.ContinuityEvidence!.ShouldContain($"'{from}'");
            state.ContinuityEvidence!.ShouldContain($"'{to}'");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task An_automatic_restart_after_the_move_holds_once_and_launches_nothing(bool pinned)
    {
        await using var w = await World.CreateAsync(pinned, recorded: A, current: Desktop, alwaysOn: true);

        await w.TickUntilDueAsync();

        w.Launches.ShouldBeEmpty();
        await w.TickUntilDueAsync();
        w.Launches.ShouldBeEmpty();
        await using var db = w.Db();
        (await db.AgentSessions.CountAsync()).ShouldBe(1);
        var state = await db.AgentSupervisionStates.SingleAsync();
        state.ContinuityReason.ShouldBe(StandingContinuityReason.TargetIncompatible);
        state.NextRestartAt.ShouldBeNull();
        var incident = await db.AgentIncidents.SingleAsync(i => i.Kind == AgentIncidentKind.StandingContinuityHeld);
        incident.Message.ShouldContain($"'{A}'");
        incident.Message.ShouldContain($"'{Desktop}'");
    }

    /// <summary>Repeated resume failures may start one new conversation, but not over one that is only on another runner.</summary>
    [Test]
    public async Task The_bounded_automatic_fresh_start_is_refused_and_held_after_the_move()
    {
        await using var w = await World.CreateAsync(pinned: false, recorded: A, current: Desktop, alwaysOn: true,
            resumeFailures: 3);

        await w.TickUntilDueAsync();

        w.Launches.ShouldBeEmpty();
        await using var db = w.Db();
        (await db.AgentSessions.CountAsync()).ShouldBe(1);
        var state = await db.AgentSupervisionStates.SingleAsync();
        state.ContinuityReason.ShouldBe(StandingContinuityReason.AutomaticFreshRefused);
        state.AutomaticFreshConsumed.ShouldBeFalse();
    }

    /// <summary>A runner-bound agent cannot be AlwaysOn, so no automatic restart reaches a runner.</summary>
    [Test]
    [Arguments(A)]
    [Arguments(Desktop)]
    public async Task An_automatic_restart_never_reaches_a_runner_the_agent_moved_to(string from)
    {
        await using var w = await World.CreateAsync(pinned: false, recorded: from, current: B, alwaysOn: true);

        await w.TickUntilDueAsync();

        w.Launches.ShouldBeEmpty();
        await using var db = w.Db();
        (await db.AgentSessions.SingleAsync()).Status.ShouldBe(SessionStatus.Stopped);
    }

    [Test]
    [Arguments(false, A, B)]
    [Arguments(true, A, B)]
    [Arguments(false, Desktop, B)]
    [Arguments(true, Desktop, B)]
    [Arguments(false, A, Desktop)]
    [Arguments(true, A, Desktop)]
    public async Task Fresh_after_the_hold_starts_one_conversation_on_the_new_runner_and_keeps_the_old_row(
        bool pinned, string from, string to)
    {
        await using var w = await World.CreateAsync(pinned, recorded: from, current: to);
        await w.TryStartAsync(new());
        w.Launches.Clear();

        (await w.TryStartAsync(new(Fresh: true))).ShouldBeNull();

        w.Launches.ShouldBe([w.Expected(to)]);
        await using var db = w.Db();
        var old = await db.AgentSessions.SingleAsync(s => s.Id == w.SessionId);
        old.Status.ShouldBe(SessionStatus.Stopped);
        old.RunnerId.ShouldBe(from == Desktop ? null : from);
        var started = await db.AgentSessions.SingleAsync(s => s.Id != w.SessionId);
        started.Status.ShouldBe(SessionStatus.Running);
        started.RunnerId.ShouldBe(to == Desktop ? null : to);
        (await db.AgentSupervisionStates.SingleAsync()).ContinuityHeldAt.ShouldBeNull();
    }

    /// <summary>
    /// An agent created for runner-b falls back to the desktop while that entry is disabled, and returns when it
    /// is enabled again. The hold on the desktop conversation names the ways out, and each of them works.
    /// </summary>
    [Test]
    [Arguments("fresh")]
    [Arguments("earlier")]
    [Arguments("restore")]
    public async Task A_disabled_and_enabled_runner_entry_gives_ways_out_that_work(string way)
    {
        await using var w = await World.CreateAsync(pinned: false, recorded: B, current: B);
        w.EnableRunner(B, false);
        (await w.TryStartAsync(new(Fresh: true))).ShouldBeNull();
        w.Launches.ShouldBe([w.Expected(Desktop)]);
        var desktop = await w.StopCurrentAsync();
        w.EnableRunner(B, true);
        w.Launches.Clear();

        var held = (await w.TryStartAsync(new())).ShouldBeOfType<ConflictException>();

        held.Code.ShouldBe(StandingContinuityState.HeldCode);
        held.Message.ShouldBe(Guidance(desktop, Desktop, B, earlier: true));
        w.Launches.ShouldBeEmpty();
        if (way == "restore")
            w.EnableRunner(B, false);
        (await w.TryStartAsync(way switch
        {
            "fresh" => new(Fresh: true),
            "earlier" => new(ResumeSessionId: w.SessionId),
            _ => new(RetryContinuity: true),
        })).ShouldBeNull();
        w.Launches.ShouldBe([w.Expected(way == "restore" ? Desktop : B)]);
        await using var db = w.Db();
        var current = Guid.Parse((await db.Agents.SingleAsync()).PersistentSessionId!);
        (current == w.SessionId).ShouldBe(way == "earlier");
        (current == desktop).ShouldBe(way == "restore");
        (await db.AgentSessions.SingleAsync(s => s.Status == SessionStatus.Running)).Id.ShouldBe(current);
        (await db.AgentSupervisionStates.SingleAsync()).ContinuityHeldAt.ShouldBeNull();
    }

    /// <summary>Only a conversation that can be resumed on the current runner is offered.</summary>
    [Test]
    [Arguments("removed-runner", SessionStatus.Stopped)]
    [Arguments(A, SessionStatus.Stopped)]
    [Arguments(B, SessionStatus.Running)]
    public async Task An_earlier_conversation_that_cannot_be_resumed_here_is_not_offered(string runner, SessionStatus status)
    {
        await using var w = await World.CreateAsync(pinned: false, recorded: A, current: B);
        await w.AddEarlierAsync(runner, status);

        (await w.TryStartAsync(new())).ShouldBeOfType<ConflictException>()
            .Message.ShouldBe(Guidance(w.SessionId, A, B, earlier: false));
    }

    private static string Guidance(Guid session, string from, string to, bool earlier) =>
        $"Conversation {session:D} is on runner '{from}', but the agent now launches on runner '{to}'. "
        + $"It was not resumed and is kept. Start fresh on '{to}'"
        + (earlier ? $", or select an earlier conversation from '{to}'. " : ". ")
        + $"To use this one again, restore the agent's runner configuration (pin or runner entry) to '{from}', then retry.";

    [Test]
    public async Task Restoring_the_runner_and_retrying_resumes_the_held_conversation_there()
    {
        await using var w = await World.CreateAsync(pinned: false, recorded: A, current: B);
        await w.TryStartAsync(new());
        w.Launches.Clear();
        await w.MoveNamedAgentAsync(A);

        (await w.TryStartAsync(new(RetryContinuity: true))).ShouldBeNull();

        w.Launches.ShouldBe([w.Expected(A)]);
        await using var db = w.Db();
        (await db.AgentSessions.SingleAsync()).Id.ShouldBe(w.SessionId);
    }

    [Test]
    public async Task History_marks_the_conversation_of_the_old_runner_unavailable()
    {
        await using var w = await World.CreateAsync(pinned: false, recorded: A, current: B);

        var item = (await w.HistoryAsync()).Items.ShouldHaveSingleItem();
        item.Eligible.ShouldBeFalse();
        item.RefusalCode.ShouldBe(RunnerChanged);

        await w.MoveNamedAgentAsync(A);
        (await w.HistoryAsync()).Items.ShouldHaveSingleItem().Eligible.ShouldBeTrue();
    }

    [Test]
    [Arguments(false, A)]
    [Arguments(true, A)]
    [Arguments(false, Desktop)]
    public async Task An_agent_that_did_not_move_resumes_with_its_own_settings(bool pinned, string runner)
    {
        await using var w = await World.CreateAsync(pinned, recorded: runner, current: runner);

        (await w.TryStartAsync(new())).ShouldBeNull();

        w.Launches.ShouldBe([w.Expected(runner)]);
        await using var db = w.Db();
        (await db.AgentSessions.SingleAsync()).Status.ShouldBe(SessionStatus.Running);
    }

    /// <summary>
    /// A recorded id that is not configured any more resolves to no runner, so nothing is launched
    /// with anyone's settings. The start is accepted and its launch fails, with no hold.
    /// </summary>
    [Test]
    [Arguments(Desktop)]
    [Arguments(B)]
    public async Task A_recorded_runner_that_is_not_configured_any_more_keeps_its_behaviour(string current)
    {
        await using var w = await World.CreateAsync(pinned: false, recorded: "removed-runner", current: current);

        (await w.TryStartAsync(new())).ShouldBeNull();

        w.Launches.ShouldBeEmpty();
        await using var db = w.Db();
        (await db.AgentSessions.SingleAsync()).Status.ShouldBe(SessionStatus.Failed);
        (await db.AgentSupervisionStates.SingleOrDefaultAsync())?.ContinuityHeldAt.ShouldBeNull();
    }

    [Test]
    public async Task A_live_session_on_the_old_runner_stays_the_only_one()
    {
        await using var w = await World.CreateAsync(pinned: false, recorded: A, current: B, status: SessionStatus.Running);

        (await w.TryStartAsync(new())).ShouldBeNull();
        (await w.TryStartAsync(new(Fresh: true))).ShouldBeOfType<ConflictException>()
            .Code.ShouldBe("standing_resume_current_active");

        w.Launches.ShouldBeEmpty();
        await using var db = w.Db();
        (await db.AgentSessions.SingleAsync()).Status.ShouldBe(SessionStatus.Running);
    }

    /// <summary>Reattach after a server restart follows the recorded runner and carries no launch settings.</summary>
    [Test]
    public async Task An_interrupted_launch_is_never_started_again_after_the_move()
    {
        await using var w = await World.CreateAsync(pinned: false, recorded: A, current: B, status: SessionStatus.Starting);

        w.Harness.LaunchQueue.ResumeInterrupted(w.SessionId, w.AgentId);
        await w.IdleAsync();

        w.Launches.ShouldBeEmpty();
        w.AdapterRunners.ShouldAllBe(runner => runner == A);
    }

    private sealed class World : IAsyncDisposable
    {
        private readonly IsolatedTestSchema _schema;
        private readonly string _root;
        private readonly string _exe;

        private PhoneHomeRunnerSettings _settings = null!;
        public TwoRunnerDirectory Directory { get; private set; } = null!;

        private World(IsolatedTestSchema schema, bool pinned, AgentKind? kind)
        {
            _schema = schema;
            _root = AgentSupervisionHarness.NewTempRoot();
            System.IO.Directory.CreateDirectory(_root);
            // The pinned agent must be Grok; a named one covers Claude's home as well.
            Kind = kind ?? (pinned ? AgentKind.Grok : AgentKind.ClaudeCode);
            var name = pinned ? "grok" : "claude";
            _exe = Path.Combine(_root, OperatingSystem.IsWindows() ? name + ".exe" : name);
        }

        public Guid AgentId { get; } = Guid.NewGuid();
        public Guid SessionId { get; } = Guid.NewGuid();
        public AgentKind Kind { get; }
        public ConcurrentQueue<string> Launches { get; } = new();
        public ConcurrentQueue<string?> AdapterRunners { get; } = new();
        public AgentSupervisionHarness.Harness Harness { get; private set; } = null!;

        public static async Task<World> CreateAsync(bool pinned, string recorded, string current,
            bool alwaysOn = false, SessionStatus status = SessionStatus.Stopped, int resumeFailures = 0, AgentKind? kind = null)
        {
            var w = new World(await TestDbFixture.CreateIsolatedSchemaAsync(), pinned, kind);
            await File.WriteAllBytesAsync(w._exe, [0x4D, 0x5A]);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(w._exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            await w.SeedAsync(pinned || current == Desktop ? null : current, recorded, alwaysOn, status, resumeFailures);
            w.Build(new PhoneHomeRunnerSettings
            {
                Enabled = true,
                LaunchTransportRetries = 0,
                Runners = new Dictionary<string, PhoneHomeRunnerEntry>(StringComparer.OrdinalIgnoreCase)
                {
                    [A] = w.Entry(A, pinned && current == A),
                    [B] = w.Entry(B, pinned && current == B),
                },
            });
            return w;
        }

        public AppDbContext Db() => new(TestDbFixture.CreateDbContextOptions(_schema.ConnectionString));

        public Task IdleAsync() => Harness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(15), default);

        /// <summary>Starts in a fresh scope, as a request does, and returns the refusal, if any.</summary>
        public async Task<Exception?> TryStartAsync(StartAgentRequest request, TimeSpan? runnerTimeout = null)
        {
            Exception? refusal = null;
            await using (var scope = Harness.Provider.CreateAsyncScope())
            {
                try
                {
                    var control = scope.ServiceProvider.GetRequiredService<AgentControlService>();
                    if (runnerTimeout is { } limit)
                        control.EarlierRunnerTimeout = limit;
                    await control.StartAsync(AgentId, request, default);
                }
                catch (HttpException ex)
                {
                    refusal = ex;
                }
            }

            await IdleAsync();
            return refusal;
        }

        public async Task TickUntilDueAsync()
        {
            await Harness.Supervisor().TickAsync(default);
            Harness.Clock.Advance(TimeSpan.FromMinutes(1));
            await Harness.Supervisor().TickAsync(default);
            await IdleAsync();
        }

        public async Task<StandingSessionHistoryDto> HistoryAsync()
        {
            await using var scope = Harness.Provider.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<AgentControlService>()
                .GetSessionsAsync(AgentId, 10, null, default);
        }

        public async Task MoveNamedAgentAsync(string runner)
        {
            await using var db = Db();
            await db.Agents.ExecuteUpdateAsync(u => u.SetProperty(a => a.RunnerId, runner));
        }

        /// <summary>The policy reads the entry on every call, so this stands for the edit and the server restart.</summary>
        public void EnableRunner(string runner, bool enabled) => _settings.Runners[runner].Enabled = enabled;

        public async Task<Guid> StopCurrentAsync()
        {
            await using var db = Db();
            var id = Guid.Parse((await db.Agents.SingleAsync()).PersistentSessionId!);
            await db.AgentSessions.Where(s => s.Id == id).ExecuteUpdateAsync(u => u
                .SetProperty(s => s.Status, SessionStatus.Stopped).SetProperty(s => s.EndedAt, DateTime.UtcNow));
            return id;
        }

        public async Task<Guid> AddEarlierAsync(string runner, SessionStatus status)
        {
            await using var db = Db();
            var id = Guid.NewGuid();
            db.AgentSessions.Add(Session(id, runner, status, SessionGeneration.Normalize(DateTime.UtcNow.AddHours(-2))));
            await db.SaveChangesAsync();
            return id;
        }

        public async Task EditSessionAsync(Action<AgentSession> edit)
        {
            await using var db = Db();
            edit(await db.AgentSessions.SingleAsync(s => s.Id == SessionId));
            await db.SaveChangesAsync();
        }

        /// <summary>The one launch that runner <paramref name="runner"/> may see: its own directory, program and homes.</summary>
        public string Expected(string runner) => runner == Desktop
            ? Describe(Desktop, _root, _exe, null, null)
            : Describe(runner, Workspace(runner), Path.GetFileNameWithoutExtension(_exe), $"/state/{runner}/grok", $"/state/{runner}/claude");

        public async ValueTask DisposeAsync()
        {
            await IdleAsync();
            await Harness.DisposeAsync();
            await _schema.DisposeAsync();
            System.IO.Directory.Delete(_root, recursive: true);
        }

        private static string Workspace(string runner) => "/work/" + runner;

        private static string Describe(string runner, string cwd, string exe, string? grokHome, string? claudeHome) =>
            $"on={runner} cwd={cwd} exe={exe} GROK_HOME={grokHome ?? "-"} CLAUDE_CONFIG_DIR={claudeHome ?? "-"}";

        private PhoneHomeRunnerEntry Entry(string id, bool pinned) => new()
        {
            Enabled = true,
            DisplayName = id,
            AllowDelegatedTasks = true,
            StandingAgentId = pinned ? AgentId : Guid.Empty,
            HostWorkspaceRoot = _root,
            RunnerWorkspace = Workspace(id),
            CallbackOrigin = $"https://{id}.test",
            SharedSecret = "secret-" + id,
            ChildGrokHome = $"/state/{id}/grok",
            ChildClaudeHome = $"/state/{id}/claude",
        };

        private async Task SeedAsync(string? agentRunner, string recorded, bool alwaysOn, SessionStatus status, int resumeFailures)
        {
            await using var db = Db();
            var at = SessionGeneration.Normalize(DateTime.UtcNow.AddHours(-1));
            var ended = status is SessionStatus.Stopped;
            db.Agents.Add(new Agent
            {
                Id = AgentId, Name = "Moved agent", Slug = "moved-agent", WorkingDirectory = _root, Kind = Kind,
                Status = ended ? AgentStatus.Stopped : AgentStatus.Running, SessionBackend = SessionBackend.PtyHost,
                AlwaysOn = alwaysOn, RunnerId = agentRunner, PersistentSessionId = SessionId.ToString("D"),
                CreatedAt = at, UpdatedAt = at,
            });
            db.AgentSessions.Add(Session(SessionId, recorded, status, at));
            if (resumeFailures > 0)
                db.AgentSupervisionStates.Add(new AgentSupervisionState
                {
                    AgentId = AgentId, AutomaticResumeFailures = resumeFailures,
                    LastAutomaticResumeSessionId = SessionId, LastAutomaticResumeStartedAt = at, UpdatedAt = at,
                });
            await db.SaveChangesAsync();
        }

        private AgentSession Session(Guid id, string recorded, SessionStatus status, DateTime at) => new()
        {
            Id = id, StandingAgentId = AgentId, DefinitionName = "fake", AgentKind = Kind,
            SessionBackend = SessionBackend.PtyHost, Status = status, Cwd = _root, Cols = 120, Rows = 30,
            CreatedAt = at, StartedAt = at, LastSeenAt = at, EndedAt = status is SessionStatus.Stopped ? at.AddMinutes(1) : null,
            RunnerId = recorded == Desktop ? null : recorded,
            RunnerStoreId = recorded == Desktop ? null : Guid.NewGuid(),
            RunnerCwd = recorded == Desktop ? null : Workspace(recorded),
        };

        private void Build(PhoneHomeRunnerSettings settings)
        {
            _settings = settings;
            Directory = new TwoRunnerDirectory(Db, Launches);
            var router = new RoutingSessionRunnerClient(Directory);
            Harness = AgentSupervisionHarness.BuildHarness(_root, [], definitionKind: Kind.ToString(),
                connectionString: _schema.ConnectionString, configure: services =>
                {
                    services.AddSingleton<IOptions<PhoneHomeRunnerSettings>>(Options.Create(settings));
                    services.AddSingleton<PhoneHomeLaunchPolicy>();
                    services.AddSingleton<ISessionRunnerDirectory>(Directory);
                    services.AddSingleton<ISessionRunnerClient>(router);
                    services.AddSingleton<IAgentProtocolAdapterFactory>(new RoutedAdapterFactory(router, AdapterRunners));
                });
            var definition = Harness.Provider.GetRequiredService<IOptionsMonitor<AgentRegistrySettings>>().CurrentValue;
            definition.GrokCredentialProbeEnabled = false;
            definition.Definitions["fake"].Exe = _exe;
        }

        /// <summary>The desktop and two connected runners. The owner of a session is its committed row, as in production.</summary>
        public sealed class TwoRunnerDirectory(Func<AppDbContext> db, ConcurrentQueue<string> launches) : ISessionRunnerDirectory
        {
            private readonly Dictionary<string, (RecordingRunner Client, Guid Store)> _remotes = new(StringComparer.Ordinal)
            {
                [A] = (new RecordingRunner(A, launches), Guid.NewGuid()),
                [B] = (new RecordingRunner(B, launches), Guid.NewGuid()),
            };

            /// <summary>What a runner answers when it is asked for its sessions; it lists none by default.</summary>
            public ConcurrentDictionary<string, Func<Task<RunnerInventory>>> Answers { get; } = new();
            public ConcurrentQueue<string> Asked { get; } = new();
            public IEnumerable<string> Kills => _remotes.Values.SelectMany(r => r.Client.Kills);

            /// <summary>The runner holds this process and answers from it, until a kill or a release ends it.</summary>
            public void Lists(string runner, Guid session, string status = "Running", DateTime? generation = null)
            {
                var client = runner == Desktop ? (RecordingRunner)Local : _remotes[runner].Client;
                client.Sessions = [new(session, 1, DateTime.UtcNow, status, null, AgentExitReason.Unknown, 0) { AcceptedStartedAt = generation }];
                if (runner != Desktop)
                    Answers[runner] = () => Task.FromResult<RunnerInventory>(new RunnerInventory.Available(client.Sessions));
            }

            public void LoseReleaseAnswer(string runner) => _remotes[runner].Client.LosesReleaseAnswer = true;

            public void Unavailable(string runner) => Answers[runner] = () =>
                Task.FromResult<RunnerInventory>(new RunnerInventory.Unavailable(RunnerInventoryReasons.PhoneHomeUnavailable));

            public ISessionRunnerClient Local { get; } = new RecordingRunner(Desktop, launches);

            public void Pane(string agent = "claude", bool attachFails = false)
            {
                var desktop = (RecordingRunner)Local;
                (desktop.PaneAgent, desktop.PaneAttachFails) = (agent, attachFails);
                desktop.Capabilities = new("", "", "", false, SessionBackends: ["herdr"], Features: [RunnerCapabilityFeatures.HerdrAttach]);
            }
            public IReadOnlyList<string> KnownRunnerIds => [Desktop, A, B];

            public ISessionRunnerClient Resolve(string? runnerId) =>
                runnerId is null ? Local
                : _remotes.TryGetValue(runnerId, out var remote) ? remote.Client
                : throw new ServiceUnavailableException("Phone-home runner is unavailable.", PhoneHomeProblemTypes.Unavailable);

            public Guid? GetLiveStoreId(string? runnerId) =>
                runnerId is not null && _remotes.TryGetValue(runnerId, out var remote) ? remote.Store : null;

            public async Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct)
            {
                await using var context = db();
                var row = await context.AgentSessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == sessionId, ct);
                return row is null ? SessionRunnerBinding.Missing.Instance
                    : row.RunnerId is null ? SessionRunnerBinding.Local.Instance
                    : new SessionRunnerBinding.Remote(new(row.RunnerId, row.RunnerStoreId!.Value, row.RunnerCwd!));
            }

            public async Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) =>
                (await GetBindingAsync(sessionId, ct) as SessionRunnerBinding.Remote)?.Owner;

            public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct)
            {
                Asked.Enqueue(runnerId ?? Desktop);
                return Answers.TryGetValue(runnerId ?? Desktop, out var answer) ? answer()
                    : Task.FromResult<RunnerInventory>(new RunnerInventory.Available([]));
            }
        }

        private sealed class RecordingRunner(string id, ConcurrentQueue<string> launches) : ISessionRunnerClient
        {
            public IReadOnlyList<SessionRunnerSessionDto> Sessions { get; set; } = [];
            public ConcurrentQueue<string> Kills { get; } = new();

            public Task<RunnerKillGenerationResult> KillGenerationAsync(Guid sessionId, DateTime expected, CancellationToken ct)
            {
                Kills.Enqueue($"{id} {sessionId:D} {expected:O}");
                if (Sessions.Any(s => s.SessionId == sessionId && s.AcceptedStartedAt is { } held && !SessionGeneration.Equal(held, expected)))
                    return Task.FromResult(new RunnerKillGenerationResult(sessionId, false, KillGenerationOutcomes.Mismatch, null));
                Sessions = [];
                return Task.FromResult(new RunnerKillGenerationResult(sessionId, true, KillGenerationOutcomes.Killed, expected));
            }

            public bool LosesReleaseAnswer { get; set; }

            /// <summary>As the runner: it names the generation it held, and none when it held nothing.</summary>
            public Task<SessionRunnerSessionDto> ReleaseSlotAsync(Guid sessionId, string reason, CancellationToken ct)
            {
                var held = Sessions.SingleOrDefault(s => s.SessionId == sessionId);
                Sessions = [];
                return LosesReleaseAnswer ? throw new TimeoutException("the answer was lost")
                    : Task.FromResult(new SessionRunnerSessionDto(sessionId, held?.Pid, DateTime.UtcNow, "Exited", null,
                        AgentExitReason.Unknown, 0) { AcceptedStartedAt = held?.AcceptedStartedAt });
            }

            public Task<bool> CancelLaunchGenerationAsync(Guid sessionId, DateTime generation, Guid storeId, CancellationToken ct) =>
                Task.FromResult(true);

            /// <summary>The kind in the pane; another kind than the agent's makes the inspection refuse.</summary>
            public string PaneAgent { get; set; } = "claude";
            public bool PaneAttachFails { get; set; }

            public RunnerCapabilitiesDto? Capabilities { get; set; }
            public Task<RunnerCapabilitiesDto?> GetCapabilitiesAsync(CancellationToken ct) => Task.FromResult(Capabilities);

            public Task<HerdrPaneInspectDto> InspectHerdrPaneAsync(string paneId, CancellationToken ct) =>
                Task.FromResult(new HerdrPaneInspectDto(paneId, "w", "t", null, null, PaneAgent, null, 1, "sh",
                    [new HerdrForegroundProcessDto(2, "claude", null, null, DateTime.UtcNow)], null, null, null, null));

            public Task<SessionRunnerSessionDto> AttachHerdrAsync(HerdrAttachRequest request, CancellationToken ct) =>
                PaneAttachFails ? throw new ConflictException("the pane is gone")
                    : Task.FromResult(new SessionRunnerSessionDto(request.SessionId, 2, DateTime.UtcNow, "Running", null, AgentExitReason.Unknown, 0));

            public Task<SessionRunnerSessionDto> StartAsync(Guid sessionId, AgentLaunchSpec spec, CancellationToken ct)
            {
                launches.Enqueue(Describe(id, spec.Cwd, spec.Exe,
                    spec.Env.GetValueOrDefault("GROK_HOME"), spec.Env.GetValueOrDefault("CLAUDE_CONFIG_DIR")));
                return Task.FromResult(Ended(sessionId));
            }

            public Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct) =>
                Task.FromResult(Sessions);
            public Task<SessionRunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct) =>
                throw new RunnerProblemException(404, "The runner does not hold this session.", "not_found");
            public Task<SessionRunnerBufferDto> GetBufferAsync(Guid sessionId, CancellationToken ct) =>
                throw new NotFoundException("Session", sessionId);
            public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct) =>
                throw new NotFoundException("Session", sessionId);
            public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid sessionId, CancellationToken ct) =>
                throw new NotFoundException("Session", sessionId);
            public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct) => Task.CompletedTask;
            public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) => Task.CompletedTask;
            public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) => Task.CompletedTask;
            public Task<SessionRunnerSessionDto> KillAsync(Guid sessionId, CancellationToken ct) => Task.FromResult(Ended(sessionId));

            public async IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(
                [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
            {
                await Task.CompletedTask;
                yield break;
            }

            private static SessionRunnerSessionDto Ended(Guid sessionId) =>
                new(sessionId, 1, DateTime.UtcNow, "Exited", 0, AgentExitReason.ProcessExited, 0);
        
            public Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(Guid sessionId, Guid taskId, CancellationToken ct) =>
                Task.FromResult<IReadOnlyList<RunnerTaskConversation>>([]);

            public Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct) =>
                Task.FromResult<RunnerTranscriptRangePage?>(null);

            public Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(HerdrPlacementCheckRequest request, CancellationToken ct) =>
                Task.FromResult(new HerdrPlacementCheckResult("create"));
}

        private sealed class RoutedAdapterFactory(ISessionRunnerClient router, ConcurrentQueue<string?> runners) : IAgentProtocolAdapterFactory
        {
            public IAgentProtocolAdapter Create(AgentKind kind) => Create(kind, null);

            public IAgentProtocolAdapter Create(AgentKind kind, string? runnerId)
            {
                runners.Enqueue(runnerId);
                return new RoutedAdapter(router, new FakeAgentProtocolAdapter());
            }
        }

        /// <summary>Sends the launch through the router, as the production adapters do; the fake answers for the process.</summary>
        private sealed class RoutedAdapter(ISessionRunnerClient router, FakeAgentProtocolAdapter inner) : IAgentProtocolAdapter
        {
            public Task<int> Exited => inner.Exited;
            public int? Pid => inner.Pid;
            public AgentExitReason ExitReason => inner.ExitReason;
            public string? AuditDirectory => inner.AuditDirectory;

            public event Action<string>? OnTextDelta
            {
                add => inner.OnTextDelta += value;
                remove => inner.OnTextDelta -= value;
            }

            public async Task StartAsync(AgentLaunchSpec spec, CancellationToken ct)
            {
                await router.StartAsync(spec.SessionId!.Value, spec, ct);
                await inner.StartAsync(spec, ct);
            }

            public Task<bool> KillAsync(TimeSpan timeout, CancellationToken ct) => inner.KillAsync(timeout, ct);
            public Task SendPromptAsync(string prompt, CancellationToken ct) => inner.SendPromptAsync(prompt, ct);
            public Task<bool> WaitForFirstPromptOutputAsync(TimeSpan timeout, CancellationToken ct) =>
                inner.WaitForFirstPromptOutputAsync(timeout, ct);
            public Task SendInputAsync(string input, CancellationToken ct) => inner.SendInputAsync(input, ct);
            public Task ResizeAsync(int cols, int rows, CancellationToken ct) => inner.ResizeAsync(cols, rows, ct);
            public Task<bool> WaitForReadyAsync(CancellationToken ct) => inner.WaitForReadyAsync(ct);
            public Task<AgentTurnResult> WaitForTurnCompleteAsync(CancellationToken ct) => inner.WaitForTurnCompleteAsync(ct);
            public string SnapshotRawOutput() => inner.SnapshotRawOutput();
            public Task<string> SnapshotRawOutputAsync(CancellationToken ct) => inner.SnapshotRawOutputAsync(ct);
            public string SnapshotRenderedScreen() => inner.SnapshotRenderedScreen();
            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }
}
