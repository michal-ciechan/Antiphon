using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Antiphon.Tests.Application;

/// <summary>CARD-0659 test kit: a real <see cref="AgentTaskService"/> with a controlled runner directory.</summary>
internal sealed class DefaultRunnerKit
{
    public required string ConnectionString { get; init; }
    public required string RepoRoot { get; init; }
    public required DelegationSettings Settings { get; init; }
    public required PhoneHomeRunnerSettings PhoneHome { get; init; }
    public required FakeRunnerDirectory Directory { get; init; }
    public bool WithDirectory { get; init; } = true;
    public AgentRegistrySettings? Registry { get; init; }
    public ISessionRunnerDirectory? RealDirectory { get; set; }

    public AgentTaskService.Caller Caller => new(null, null, RepoRoot);

    public static DefaultRunnerKit Create(
        string connectionString,
        string? defaultRunnerId,
        bool eligible = true,
        bool phoneHomeEnabled = true,
        bool delegatedTasks = true,
        bool withDirectory = true,
        Exception? fault = null,
        bool grokProbe = false,
        RunnerProviderAuthDto? grokAuth = null,
        string allowedRunnerId = "server2",
        ISessionRunnerDirectory? realDirectory = null)
    {
        var repoRoot = FindRepoRoot();
        AgentRegistrySettings? registry = null;
        if (grokProbe)
        {
            registry = new AgentRegistrySettings { GrokCredentialProbeEnabled = true };
            registry.Definitions["grok"] = new AgentDefinition { Kind = "Grok", Exe = "grok" };
        }

        return new DefaultRunnerKit
        {
            ConnectionString = connectionString,
            RepoRoot = repoRoot,
            Settings = new DelegationSettings { AllowedRoots = [repoRoot], DefaultRunnerId = defaultRunnerId },
            PhoneHome = new PhoneHomeRunnerSettings
            {
                Enabled = phoneHomeEnabled,
                AllowedRunnerId = allowedRunnerId,
                AllowDelegatedTasks = delegatedTasks,
                HostWorkspaceRoot = repoRoot,
                CallbackOrigin = "https://antiphon.test",
                SharedSecret = "x",
                ChildGrokHome = "/state/grok",
            },
            Directory = new FakeRunnerDirectory(eligible, fault, grokAuth),
            WithDirectory = withDirectory,
            Registry = registry,
            RealDirectory = realDirectory,
        };
    }

    public AppDbContext Context() => new(TestDbFixture.CreateDbContextOptions(ConnectionString));

    public AgentTaskService Service(AppDbContext db, RunnerDefaultSettingsService? runnerDefaults = null,
        bool withRouting = false, IEventBus? eventBus = null,
        AgentRegistrySettings? registry = null) => new(
        new AgentTaskStore(db),
        new DelegationWorkspaceResolver(NullLogger<DelegationWorkspaceResolver>.Instance),
        Options.Create(Settings),
        eventBus ?? new MockEventBus(),
        new RecordingSessionStopper(),
        TimeProvider.System,
        NullLogger<AgentTaskService>.Instance,
        modelAvailability: withRouting
            ? new ModelAvailability(new Antiphon.Server.Infrastructure.Data.ModelAvailabilityStore(db), TimeProvider.System, NullLogger<ModelAvailability>.Instance) : null,
        routingPins: withRouting
            ? new RoutingPinService(new RoutingPinStore(db), new EfUnitOfWork(db), TimeProvider.System, NullLogger<RoutingPinService>.Instance) : null,
        complexityRouting: withRouting
            ? new ComplexityRoutingService(new ComplexityChainStore(db, new EfUnitOfWork(db)), Options.Create(Settings), TimeProvider.System,
                new ModelAvailability(new Antiphon.Server.Infrastructure.Data.ModelAvailabilityStore(db), TimeProvider.System, NullLogger<ModelAvailability>.Instance)) : null,
        registrySettings: (registry ?? Registry) is { } configured ? Options.Create(configured) : null,
        phoneHome: new PhoneHomeLaunchPolicy(Options.Create(PhoneHome)),
        runners: RealDirectory ?? (WithDirectory ? Directory : null),
        runnerDefaults: runnerDefaults);

    public sealed record Saved(AgentTask Task, string Created, IReadOnlyList<string> Warnings);

    /// <summary>Reads the row and its events through a fresh context: what was persisted, not what is tracked.</summary>
    public async Task<Saved> ReadAsync(Guid taskId)
    {
        await using var db = Context();
        var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == taskId);
        var events = await db.AgentTaskEvents.AsNoTracking()
            .Where(e => e.AgentTaskId == taskId)
            .ToListAsync();
        var created = events.Single(e => e.Type == AgentTaskEventType.Created).Detail ?? "";
        var warnings = events.Where(e => e.Type == AgentTaskEventType.Warning).Select(e => e.Detail ?? "").ToList();
        return new Saved(task, created, warnings);
    }

    public async Task<int> TaskCountAsync()
    {
        await using var db = Context();
        return await db.AgentTasks.CountAsync();
    }

    public async Task<Agent> SeedStandingAgentAsync()
    {
        var now = DateTime.UtcNow;
        var sessionId = Guid.NewGuid();
        var agent = new Agent
        {
            Id = Guid.NewGuid(),
            Name = "c659-seat-" + Guid.NewGuid().ToString("N")[..8],
            WorkingDirectory = RepoRoot,
            Details = "CARD-0659 standing seat",
            Status = AgentStatus.Idle,
            Kind = AgentKind.ClaudeCode,
            ModelLevel = AgentModelLevel.Medium,
            PersistentSessionId = sessionId.ToString("D"),
            CreatedAt = now.AddMinutes(-30),
            UpdatedAt = now,
        };
        agent.Slug = agent.Name;
        await using var db = Context();
        db.AgentSessions.Add(new AgentSession
        {
            Id = sessionId,
            DefinitionName = "claude",
            AgentKind = AgentKind.ClaudeCode,
            Status = SessionStatus.Running,
            Cwd = RepoRoot,
            Cols = 120,
            Rows = 30,
            CreatedAt = now.AddMinutes(-30),
            StartedAt = now.AddMinutes(-30),
            LastSeenAt = now,
        });
        db.Agents.Add(agent);
        await db.SaveChangesAsync();
        return agent;
    }

    public static int Occurrences(string text, string needle)
    {
        var count = 0;
        for (var at = text.IndexOf(needle, StringComparison.Ordinal); at >= 0;
             at = text.IndexOf(needle, at + needle.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Antiphon.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Antiphon.sln was not found.");
    }

    /// <summary>
    /// A directory whose readiness answer is controlled: eligible returns the client, not eligible
    /// throws the same typed refusal <c>PhoneHomeRunnerDirectory.Resolve</c> does.
    /// </summary>
    internal sealed class FakeRunnerDirectory(bool eligible, Exception? fault, RunnerProviderAuthDto? grokAuth)
        : ISessionRunnerDirectory
    {
        public List<string?> ResolveCalls { get; } = [];
        public FakeRunnerClient Client { get; } = new(grokAuth);
        public ISessionRunnerClient Local => Client;
        public IReadOnlyList<string> KnownRunnerIds => ["local", "server2"];
        public Guid? GetLiveStoreId(string? runnerId) => string.IsNullOrWhiteSpace(runnerId) ? null : Guid.NewGuid();

        public Task<RunnerDescriptor?> DescribeAsync(string? runnerId, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(runnerId) || RunnerRequestIntent.IsDesktopAlias(runnerId))
            {
                return Task.FromResult<RunnerDescriptor?>(new RunnerDescriptor(
                    "desktop", "Desktop", "windows", DateTimeOffset.UtcNow, true, true, false, null,
                    new RunnerCapabilitiesDto("InboxConhost", "inbox", "test", false,
                        Features: [RunnerPlatformWire.Feature], Platform: "windows")));
            }

            var platform = eligible ? "linux" : null;
            return Task.FromResult<RunnerDescriptor?>(new RunnerDescriptor(
                runnerId, runnerId, platform, DateTimeOffset.UtcNow, eligible, eligible, !eligible, null,
                platform is null ? null : new RunnerCapabilitiesDto("InboxConhost", "inbox", "test", false,
                    Features: [RunnerPlatformWire.Feature], Platform: platform)));
        }

        public ISessionRunnerClient Resolve(string? runnerId)
        {
            ResolveCalls.Add(runnerId);
            if (fault is not null)
                throw fault;
            if (!eligible)
                throw new ServiceUnavailableException("Phone-home runner has not completed recovery.", PhoneHomeProblemTypes.Unavailable);
            return Client;
        }

        public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult<SessionRunnerOwner?>(null);
        public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult<SessionRunnerBinding>(SessionRunnerBinding.Missing.Instance);
        public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct) =>
            throw new InvalidOperationException("CARD-0659 D-3: placement must not use inventory.");
    }

    internal sealed class FakeRunnerClient(RunnerProviderAuthDto? answer) : ISessionRunnerClient
    {
        public List<string> Providers { get; } = [];
        public Task<RunnerProviderAuthDto?> GetProviderAuthAsync(string provider, CancellationToken ct)
        {
            Providers.Add(provider);
            return Task.FromResult(answer);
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
