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
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class ClaudeCredentialProbeDispatcherTests
{
    [Test]
    public async Task Runner_bound_claude_with_a_logged_out_runner_fails_before_any_worktree()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var (parentId, taskId) = await SeedAsync(schema, workspace.Path);
        var probe = new ProbeClient(new RunnerProviderAuthDto("claude", false, "none", null,
            DateTimeOffset.UtcNow, null));

        await CreateDispatcher(schema, probe, enabled: true).TickAsync(CancellationToken.None);

        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var task = await db.AgentTasks.SingleAsync(t => t.Id == taskId);
        task.Status.ShouldBe(AgentTaskStatus.Failed);
        task.FailureCode.ShouldBe(AgentTaskFailureCode.AuthenticationRequired);
        task.FailureReason.ShouldContain("claude auth login");
        // CARD-0628 D-1: the setup-token is the primary remedy, the interactive login the fallback.
        var reason = task.FailureReason!;
        reason.IndexOf("CLAUDE_CODE_OAUTH_TOKEN (from `claude setup-token`)", StringComparison.Ordinal)
            .ShouldBeInRange(0, reason.IndexOf("claude auth login", StringComparison.Ordinal));
        reason.ShouldContain("ANTHROPIC_API_KEY is never used");
        task.AgentSessionId.ShouldBeNull();
        task.WorktreePath.ShouldBeNull();
        (await db.AgentIncidents.CountAsync(i => i.Kind == AgentIncidentKind.ProviderSignInRequired
            && i.FailureReason == "claude-home:server2:/state/claude")).ShouldBe(1);
        var notes = await db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == parentId).Select(m => m.Body).ToListAsync();
        notes.ShouldContain(n => n.Contains("claude auth login", StringComparison.Ordinal));
        probe.Requests.ShouldBe(1);
    }

    [Test]
    public async Task Probe_disabled_does_not_fail()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var (_, taskId) = await SeedAsync(schema, workspace.Path);
        var probe = new ProbeClient(new RunnerProviderAuthDto("claude", false, "none", null,
            DateTimeOffset.UtcNow, null));

        await CreateDispatcher(schema, probe, enabled: false).TickAsync(CancellationToken.None);

        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var task = await db.AgentTasks.SingleAsync(t => t.Id == taskId);
        task.FailureCode.ShouldNotBe(AgentTaskFailureCode.AuthenticationRequired);
        (task.FailureReason ?? "").ShouldNotContain("claude auth login");
        probe.Requests.ShouldBe(0);
    }

    /// <summary>
    /// CARD-0744. With two runners the gate after the claim follows the flag of the task's own runner,
    /// as the question before the claim already does. The flat key is a leftover that a runner map ignores.
    /// </summary>
    [Test]
    public async Task C0744_Post_claim_gate_uses_the_flag_of_the_tasks_own_runner()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var (_, probedId) = await SeedAsync(schema, workspace.Path, runnerId: "runner-a");
        var (_, unprobedId) = await SeedAsync(schema, workspace.Path, runnerId: "runner-b");
        var probe = new ProbeClient(new RunnerProviderAuthDto("claude", false, "none", null,
            DateTimeOffset.UtcNow, null));
        var settings = PhoneHome(enabled: false);
        settings.Runners["runner-a"] = Entry("/state/runner-a/claude", claudeProbe: true);
        settings.Runners["runner-b"] = Entry("/state/runner-b/claude", claudeProbe: false);

        await CreateDispatcher(schema, probe, settings).TickAsync(CancellationToken.None);

        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var probed = await db.AgentTasks.SingleAsync(t => t.Id == probedId);
        probed.Status.ShouldBe(AgentTaskStatus.Failed);
        probed.FailureCode.ShouldBe(AgentTaskFailureCode.AuthenticationRequired);
        probed.FailureReason.ShouldNotBeNull().ShouldContain("CLAUDE_CONFIG_DIR=/state/runner-a/claude");
        probed.WorktreePath.ShouldBeNull();
        var unprobed = await db.AgentTasks.SingleAsync(t => t.Id == unprobedId);
        unprobed.FailureCode.ShouldNotBe(AgentTaskFailureCode.AuthenticationRequired);
        probe.Requests.ShouldBe(1, "runner-b turned its probe off, so only runner-a is asked");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Unknown_or_null_answers_proceed(bool answerIsNull)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var (_, taskId) = await SeedAsync(schema, workspace.Path);
        var answer = answerIsNull ? null : new RunnerProviderAuthDto("claude", null, null, null,
            DateTimeOffset.UtcNow, "unavailable");
        var probe = new ProbeClient(answer);

        await CreateDispatcher(schema, probe, enabled: true).TickAsync(CancellationToken.None);

        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var task = await db.AgentTasks.SingleAsync(t => t.Id == taskId);
        task.FailureCode.ShouldNotBe(AgentTaskFailureCode.AuthenticationRequired);
        (task.FailureReason ?? "").ShouldNotContain("claude auth login");
        probe.Requests.ShouldBe(1);
    }

    [Test]
    public async Task Grok_runner_bound_task_is_not_probed_for_claude()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var (_, taskId) = await SeedAsync(schema, workspace.Path, AgentKind.Grok);
        var probe = new ProbeClient(new RunnerProviderAuthDto("claude", false, "none", null,
            DateTimeOffset.UtcNow, null));

        await CreateDispatcher(schema, probe, enabled: true).TickAsync(CancellationToken.None);

        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var task = await db.AgentTasks.SingleAsync(t => t.Id == taskId);
        task.FailureCode.ShouldNotBe(AgentTaskFailureCode.AuthenticationRequired);
        probe.Requests.ShouldBe(0);
    }

    [Test]
    public async Task Slow_or_silent_probe_does_not_hold_the_claim_row_lock()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var (_, taskId) = await SeedAsync(schema, workspace.Path);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<RunnerProviderAuthDto?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new ProbeClient(_ =>
        {
            entered.TrySetResult();
            return release.Task;
        });

        var tick = CreateDispatcher(schema, probe, enabled: true).TickAsync(CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString)))
        {
            db.Database.SetCommandTimeout(2);
            var updated = await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE \"AgentTasks\" SET \"Title\" = \"Title\" WHERE \"Id\" = {taskId}");
            updated.ShouldBe(1);
        }

        release.TrySetResult(new RunnerProviderAuthDto(
            "claude", false, "none", null, DateTimeOffset.UtcNow, null));
        await tick.WaitAsync(TimeSpan.FromSeconds(10));

        await using var verify = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var task = await verify.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == taskId);
        task.Status.ShouldBe(AgentTaskStatus.Failed);
        task.FailureCode.ShouldBe(AgentTaskFailureCode.AuthenticationRequired);
        task.WorktreePath.ShouldBeNull();
        probe.Requests.ShouldBe(1);
    }

    private static async Task<(Guid ParentId, Guid TaskId)> SeedAsync(
        IsolatedTestSchema schema, string path, AgentKind kind = AgentKind.ClaudeCode, string runnerId = "server2")
    {
        var now = DateTime.UtcNow;
        var parentId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        db.AgentSessions.Add(new AgentSession
        {
            Id = parentId, DefinitionName = "claude", AgentKind = AgentKind.ClaudeCode,
            Status = SessionStatus.Running, Cwd = path, Cols = 120, Rows = 30,
            CreatedAt = now, StartedAt = now, LastSeenAt = now,
        });
        db.AgentTasks.Add(new AgentTask
        {
            Id = taskId, RootTaskId = taskId, Title = "remote Claude", Goal = "reply",
            Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Code, AgentKind = kind,
            ModelLevel = AgentModelLevel.Frontier, Workspace = WorkspaceMode.Worktree,
            WorkingDirectory = path, RunnerId = runnerId, Status = AgentTaskStatus.Queued,
            ReplyTo = AgentTaskReplyTo.Session, ParentSessionId = parentId,
            CreatedAt = now, ConcurrencyToken = Guid.NewGuid(),
        });
        await db.SaveChangesAsync();
        return (parentId, taskId);
    }

    private static PhoneHomeRunnerSettings PhoneHome(bool enabled) => new()
    {
        Enabled = true, AllowedRunnerId = "server2", AllowDelegatedTasks = true,
        HostWorkspaceRoot = @"C:\src\Antiphon", CallbackOrigin = "https://antiphon.desktop.codeperf.net",
        SharedSecret = "x", ClaudeAuthProbeEnabled = enabled,
    };

    private static PhoneHomeRunnerEntry Entry(string claudeHome, bool claudeProbe) => new()
    {
        AllowDelegatedTasks = true, HostWorkspaceRoot = @"C:\src\Antiphon",
        CallbackOrigin = "https://antiphon.desktop.codeperf.net", SharedSecret = "x",
        ChildClaudeHome = claudeHome, ClaudeAuthProbeEnabled = claudeProbe,
    };

    private static AgentTaskDispatcher CreateDispatcher(IsolatedTestSchema schema, ProbeClient probe, bool enabled) =>
        CreateDispatcher(schema, probe, PhoneHome(enabled));

    private static AgentTaskDispatcher CreateDispatcher(
        IsolatedTestSchema schema, ProbeClient probe, PhoneHomeRunnerSettings phoneHome)
    {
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
        services.AddSingleton(Options.Create(new DelegationSettings
        {
            MaxConcurrentTasks = 512, AllowedRoots = ["C:\\", "/"],
        }));
        services.AddSingleton(Options.Create(new AgentSessionSettings()));
        services.AddOptions<AgentRegistrySettings>().Configure(s =>
        {
            s.DefaultDefinition = "claude";
            s.GrokCredentialProbeEnabled = false;
            s.Definitions["claude"] = new AgentDefinition { Kind = "ClaudeCode", Exe = "claude.exe" };
            s.Definitions["grok"] = new AgentDefinition { Kind = "Grok", Exe = "grok.exe" };
        });
        services.AddSingleton<AgentRegistry>();
        services.AddSingleton<AgentSessionLaunchQueue>();
        services.TryAddScoped<IAgentSessionLaunchQueueStore, AgentSessionLaunchQueueStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddSingleton<AgentSessionRuntime>();
        services.TryAddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
        services.TryAddScoped<ISessionMessageQueueStore, SessionMessageQueueStore>();
        services.AddSingleton<SessionMessageQueueService>();
        services.AddSingleton<IDelegateSessionStopper, RecordingSessionStopper>();
        services.AddSingleton<DelegationWorkspaceResolver>();
        services.AddDelegationWorktreeGraph(new GitSettings
        {
            WorktreeBasePath = Path.Combine(Path.GetTempPath(), $"antiphon-claude-probe-{Guid.NewGuid():N}"),
        });
        services.AddSingleton(Options.Create(phoneHome));
        services.AddSingleton<PhoneHomeLaunchPolicy>();
        services.AddSingleton<ISessionRunnerDirectory>(new ProbeDirectory(probe));
        services.TryAddScoped<IAgentTaskStore, AgentTaskStore>();
        services.AddScoped<AgentTaskService>();
        services.AddPhase9DispatcherStore();
        services.AddScoped<AgentTaskDispatcher>();
        return services.BuildServiceProvider().CreateScope().ServiceProvider
            .GetRequiredService<AgentTaskDispatcher>();
    }

    private sealed class TempWorkspace : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("antiphon-claude-probe-ws").FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    private sealed class ProbeDirectory(ProbeClient client) : ISessionRunnerDirectory
    {
        public ISessionRunnerClient Local => client;
        public IReadOnlyList<string> KnownRunnerIds => ["local", "server2"];
        public Guid? GetLiveStoreId(string? runnerId) => string.IsNullOrWhiteSpace(runnerId) ? null : Guid.NewGuid();
        public ISessionRunnerClient Resolve(string? runnerId) => client;
        public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult<SessionRunnerOwner?>(null);
        public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult<SessionRunnerBinding>(SessionRunnerBinding.Missing.Instance);
        public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct) =>
            Task.FromResult<RunnerInventory>(new RunnerInventory.Unavailable("test"));
    }

    private sealed class ProbeClient : ISessionRunnerClient
    {
        private readonly Func<CancellationToken, Task<RunnerProviderAuthDto?>> _answer;

        public ProbeClient(RunnerProviderAuthDto? answer)
            : this(_ => Task.FromResult(answer))
        {
        }

        public ProbeClient(Func<CancellationToken, Task<RunnerProviderAuthDto?>> answer) => _answer = answer;

        public int Requests { get; private set; }

        public Task<RunnerProviderAuthDto?> GetProviderAuthAsync(string provider, CancellationToken ct)
        {
            provider.ShouldBe("claude");
            Requests++;
            return _answer(ct);
        }
        public Task<SessionRunnerSessionDto> StartAsync(Guid id, AgentLaunchSpec spec, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<SessionRunnerSessionDto>>([]);
        public Task<SessionRunnerSessionDto> GetAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerBufferDto> GetBufferAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task SendInputAsync(Guid id, string input, CancellationToken ct) => throw new NotSupportedException();
        public Task ClearLiveBufferAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task ResizeAsync(Guid id, int cols, int rows, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerSessionDto> KillAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public async IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }
    
        public Task<RunnerKillGenerationResult> KillGenerationAsync(Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct) =>
            Task.FromResult(new RunnerKillGenerationResult(sessionId, false, KillGenerationOutcomes.Missing, null));

        public Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(Guid sessionId, Guid taskId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RunnerTaskConversation>>([]);

        public Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct) =>
            Task.FromResult<RunnerTranscriptRangePage?>(null);

        public Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(HerdrPlacementCheckRequest request, CancellationToken ct) =>
            Task.FromResult(new HerdrPlacementCheckResult("create"));
}
}