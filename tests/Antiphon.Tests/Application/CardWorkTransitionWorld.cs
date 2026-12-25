using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Antiphon.Server.Composition;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.Pty;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.WorkspaceHooks;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Antiphon.Tests.Application;

/// <summary>
/// One migrated schema, one project, one board with the four columns, and the services the
/// sweep needs. The isolated schema is what makes a GLOBAL sweep safe to run in a shared
/// container: there are no other tests' cards in it to move.
/// </summary>
internal sealed class CardWorkTransitionWorld : IAsyncDisposable
{
    private readonly IsolatedTestSchema _schema;
    private readonly ServiceProvider _provider;
    private readonly string _tempRoot;
    private int _cardNumber;

    private CardWorkTransitionWorld(IsolatedTestSchema schema, ServiceProvider provider, string tempRoot,
        MockEventBus eventBus, Guid boardId)
    {
        _schema = schema;
        _provider = provider;
        _tempRoot = tempRoot;
        EventBus = eventBus;
        BoardId = boardId;
    }

    public MockEventBus EventBus { get; }

    public Guid BoardId { get; }

    public DateTime Now { get; } = DateTime.UtcNow;

    public static async Task<CardWorkTransitionWorld> CreateAsync(bool enabled = true, Action<IServiceCollection>? configure = null)
    {
        var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var tempRoot = Path.Combine(Path.GetTempPath(), $"antiphon-card-transitions-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(options =>
            options.UseNpgsql(schema.ConnectionString, npgsql =>
            {
                npgsql.MigrationsAssembly(AppDbContext.MigrationsAssembly);
                npgsql.SetPostgresVersion(16, 0);
            }));
        var eventBus = new MockEventBus();
        services.AddSingleton(eventBus);
        services.AddSingleton<IEventBus>(eventBus);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IOptions<AgentSessionSettings>>(Options.Create(new AgentSessionSettings
        {
            FirstDeltaTimeoutMs = 1_000,
            KillGraceMs = 100,
            SignalRMaxChunkChars = 16 * 1024,
            ReplayBufferMaxChars = 128 * 1024,
            SessionLogPath = Path.Combine(tempRoot, "session-logs"),
        }));
        services.AddSingleton<IOptions<OrchestratorSettings>>(Options.Create(new OrchestratorSettings
        {
            InternalTrackerRepositoryPathPrefix = tempRoot,
        }));
        services.AddSingleton<IOptions<DelegationSettings>>(Options.Create(new DelegationSettings()));
        services.AddSingleton<IOptions<CardWorkTransitionSettings>>(
            Options.Create(new CardWorkTransitionSettings { Enabled = enabled }));
        services.AddSingleton<IOptionsMonitor<AgentRegistrySettings>>(
            new TransitionOptionsMonitor<AgentRegistrySettings>(new AgentRegistrySettings
            {
                DefaultDefinition = "fake",
                Definitions =
                {
                    ["fake"] = new AgentDefinition
                    {
                        Kind = "Raw",
                        Exe = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                    },
                },
            }));
        services.AddSingleton<AgentRegistry>();
        services.AddSingleton<IWorktreeManager>(new NoWorktreeManager());
        services.AddSingleton<IAgentProtocolAdapterFactory>(new NoAdapterFactory());
        services.AddSingleton<IWorkspaceHookRunner>(
            new WorkspaceHookRunner(NullLogger<WorkspaceHookRunner>.Instance));
        services.AddScoped<WorkspaceHookService>();
        services.AddSingleton<AgentSessionRuntime>();
        services.TryAddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
        services.TryAddScoped<ISessionMessageQueueStore, SessionMessageQueueStore>();
        services.AddSingleton<SessionMessageQueueService>();
        services.TryAddScoped<IAgentSessionStore, AgentSessionStore>();
        services.AddScoped<AgentSessionService>();
        services.AddScoped<AgentSessionLaunchComposer>();
        services.TryAddScoped<IAgentSessionLaunchComposerStore, AgentSessionLaunchComposerStore>();
        services.AddScoped<RetryScheduler>();
        services.AddScoped<IExternalTrackerSyncStore, ExternalTrackerSyncStore>();
        services.AddScoped<ExternalTrackerSyncService>();
        services.AddSingleton<OrchestratorControlState>();
        services.AddSingleton<AgentSessionLaunchQueue>();
        services.TryAddScoped<IAgentSessionLaunchQueueStore, AgentSessionLaunchQueueStore>();
        services.TryAddScoped<IOrchestratorStore, OrchestratorStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddScoped<OrchestratorService>();
        services.AddScoped<CardWorkflowRunFactory>();
        services.TryAddScoped<IAgentStore, AgentStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.TryAddScoped<IHerdrLaneStore, HerdrLaneStore>();
        services.AddScoped<AgentService>();
        services.AddSingleton<IDirectoryWriter>(
            new Antiphon.Server.Infrastructure.FileSystem.FileSystemDirectoryWriter(
                new System.IO.Abstractions.FileSystem()));
        services.AddScoped<IBoardStore, BoardStore>();
        services.AddScoped<IBoardRuntimeStore, BoardRuntimeStore>();
        services.AddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddScoped<BoardService>();
        services.AddGitWorkspaceService();
        services.AddScoped<AgentReviewCheckpointService>();
        services.TryAddScoped<IAgentReviewCheckpointStore, AgentReviewCheckpointStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddScoped<CardService>();
        services.TryAddScoped<ICardStore, CardStore>();
        services.TryAddScoped<ICardContextUsageReader, CardContextUsageReader>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.TryAddScoped<IRowLocks, EfRowLocks>();
        services.TryAddScoped<IAdvisoryLocks, EfAdvisoryLocks>();
        services.AddScoped<ICardWorkTransitionStore, CardWorkTransitionStore>();
        services.AddScoped<CardWorkTransitionService>();
        services.AddLogging();

        configure?.Invoke(services);
        var provider = services.BuildServiceProvider();
        var boardId = await SeedBoardAsync(provider, tempRoot);
        return new CardWorkTransitionWorld(schema, provider, tempRoot, eventBus, boardId);
    }

    private static async Task<Guid> SeedBoardAsync(ServiceProvider provider, string tempRoot)
    {
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTime.UtcNow;
        var project = new Project
        {
            Id = Guid.NewGuid(),
            Name = "Transition project",
            GitRepositoryUrl = "https://example.test/transitions.git",
            LocalRepositoryPath = Path.Combine(tempRoot, "repo"),
            BaseBranch = "main",
            CreatedAt = now,
            UpdatedAt = now,
        };
        var board = new Board
        {
            Id = Guid.NewGuid(),
            ProjectId = project.Id,
            Name = "Transitions",
            MaxConcurrentSessions = 1,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.AddRange(project, board);

        var columns = new (string Key, string Name, CardStatus Status, bool Active, bool Terminal)[]
        {
            ("backlog", "Backlog", CardStatus.Backlog, false, false),
            ("in-progress", "In Progress", CardStatus.InProgress, true, false),
            ("review", "Review", CardStatus.Review, false, false),
            ("needs-decision", "Needs decision", CardStatus.NeedsDecision, false, false),
            ("done", "Done", CardStatus.Done, false, true),
            ("canceled", "Canceled", CardStatus.Canceled, false, true),
        };
        for (var i = 0; i < columns.Length; i++)
        {
            var (key, name, status, active, terminal) = columns[i];
            db.BoardColumns.Add(new BoardColumn
            {
                Id = Guid.NewGuid(),
                BoardId = board.Id,
                StateKey = key,
                Name = name,
                ColumnOrder = i,
                CardStatus = status,
                IsActive = active,
                IsTerminal = terminal,
                CreatedAt = now,
                UpdatedAt = now,
            });
        }

        await db.SaveChangesAsync();
        return board.Id;
    }

    public async Task<int> ScanAsync(CancellationToken ct = default)
    {
        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<CardWorkTransitionService>()
            .ScanAsync(ct);
    }

    public async Task<Card> SeedCardAsync(
        CardStatus status,
        bool archived = false,
        bool owned = false,
        Guid? assignedAgentId = null,
        int? queuePosition = null)
    {
        await using var scope = _provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var column = await db.BoardColumns.FirstAsync(c => c.BoardId == BoardId && c.CardStatus == status);

        Guid? ownerSessionId = null;
        if (owned)
        {
            var session = new AgentSession
            {
                Id = Guid.NewGuid(),
                DefinitionName = "fake",
                AgentKind = AgentKind.ClaudeCode,
                Status = SessionStatus.Running,
                Cwd = _tempRoot,
                Cols = 120,
                Rows = 30,
                CreatedAt = Now,
                StartedAt = Now,
                LastSeenAt = Now,
            };
            db.AgentSessions.Add(session);
            await db.SaveChangesAsync();
            ownerSessionId = session.Id;
        }

        var card = new Card
        {
            Id = Guid.NewGuid(),
            BoardId = BoardId,
            BoardColumnId = column.Id,
            Identifier = $"CARD-{Interlocked.Increment(ref _cardNumber):0000}",
            Title = $"Transition card {status}",
            Description = "Sweep test.",
            Status = status,
            OwnerSessionId = ownerSessionId,
            AssignedAgentId = assignedAgentId,
            AgentQueuePosition = queuePosition,
            ArchivedAt = archived ? Now : null,
            ArchivedReason = archived ? "Sweep test." : null,
            // Older than any evidence a test seeds, so the edge trigger fires unless a test
            // deliberately records a newer human move.
            CreatedAt = Now.AddDays(-30),
            UpdatedAt = Now.AddDays(-30),
        };
        db.Cards.Add(card);
        await db.SaveChangesAsync();
        return card;
    }

    public async Task<Agent> SeedAgentAsync()
    {
        await using var scope = _provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var agent = new Agent
        {
            Id = Guid.NewGuid(),
            Name = $"transition-{Guid.NewGuid():N}"[..24],
            Slug = $"tr-{Guid.NewGuid():N}"[..18],
            WorkingDirectory = _tempRoot,
            Details = "Sweep test agent.",
            BoardId = BoardId,
            CreatedAt = Now,
            UpdatedAt = Now,
        };
        db.Agents.Add(agent);
        await db.SaveChangesAsync();
        return agent;
    }

    public async Task<AgentTask> SeedTaskAsync(
        Guid? cardId,
        AgentTaskStatus status,
        DateTime? dispatchedAt = null,
        DateTime? completedAt = null,
        AgentTaskRole role = AgentTaskRole.Code)
    {
        await using var scope = _provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var id = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = id,
            RootTaskId = id,
            Depth = 0,
            Title = "Bound task",
            Goal = "Sweep test task.",
            Kind = AgentTaskKind.Worker,
            Role = role,
            CardId = cardId,
            ModelLevel = AgentModelLevel.High,
            WorkingDirectory = _tempRoot,
            Status = status,
            DispatchedAt = dispatchedAt,
            CompletedAt = completedAt,
            CreatedAt = dispatchedAt ?? Now,
        };
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        return task;
    }

    /// <summary>
    /// Records what a human's <c>scripts/antiphon card move</c> leaves behind: a Move revision at a chosen
    /// time. <paramref name="apply"/> also lands the card in that column, for the cases where
    /// the sweep then has somewhere to move it from.
    /// </summary>
    public async Task SeedHumanMoveAsync(Guid cardId, CardStatus to, DateTime at, bool apply = false)
    {
        await using var scope = _provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var card = await db.Cards.FirstAsync(c => c.Id == cardId);
        var column = await db.BoardColumns.FirstAsync(c => c.BoardId == BoardId && c.CardStatus == to);

        db.CardRevisions.Add(new CardRevision
        {
            Id = Guid.NewGuid(),
            CardId = cardId,
            RevisionNumber = ++card.RevisionCount,
            Kind = CardRevisionKind.Move,
            FromColumnId = card.BoardColumnId,
            ToColumnId = column.Id,
            FromStatus = card.Status,
            ToStatus = to,
            Reason = "needs another pass",
            CreatedAt = at,
        });
        if (apply)
        {
            card.BoardColumnId = column.Id;
            card.Status = to;
        }

        await db.SaveChangesAsync();
    }

    public AppDbContext CreateContext() =>
        new(TestDbFixture.CreateDbContextOptions(_schema.ConnectionString));

    public async Task<Card> ReadCardAsync(Guid cardId)
    {
        await using var scope = _provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Cards.AsNoTracking().FirstAsync(c => c.Id == cardId);
    }

    public async Task<List<CardRevision>> MovesAsync(Guid cardId)
    {
        await using var scope = _provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.CardRevisions.AsNoTracking()
            .Where(r => r.CardId == cardId && r.Kind == CardRevisionKind.Move && r.EditedBy == "card-transitions")
            .OrderBy(r => r.RevisionNumber)
            .ToListAsync();
    }

    public async Task<int> MoveCountAsync(Guid cardId) => (await MovesAsync(cardId)).Count;

    public async Task<CardRevision> LatestMoveAsync(Guid cardId) => (await MovesAsync(cardId))[^1];

    public async Task<MoveCardResult> MoveToAsync(Guid cardId, CardStatus to, string reason)
    {
        await using var scope = _provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var card = await db.Cards.SingleAsync(c => c.Id == cardId);
        var column = await db.BoardColumns.FirstAsync(c => c.BoardId == BoardId && c.CardStatus == to);
        return await scope.ServiceProvider.GetRequiredService<CardService>()
            .MoveAsync(cardId, new MoveCardRequest(column.Id, card.ConcurrencyToken, reason), CancellationToken.None);
    }

    public async Task<ReopenCardResult> ReopenToAsync(Guid cardId, CardStatus to, string reason)
    {
        await using var scope = _provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var card = await db.Cards.SingleAsync(c => c.Id == cardId);
        var column = await db.BoardColumns.FirstAsync(c => c.BoardId == BoardId && c.CardStatus == to);
        return await scope.ServiceProvider.GetRequiredService<CardService>()
            .ReopenAsync(cardId, new ReopenCardRequest(card.ConcurrencyToken, reason, column.Id), CancellationToken.None);
    }

    public async Task<List<CardRevision>> DecisionRevisionsAsync(Guid cardId)
    {
        await using var scope = _provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.CardRevisions.AsNoTracking()
            .Where(r => r.CardId == cardId && r.ToStatus == CardStatus.NeedsDecision)
            .OrderBy(r => r.RevisionNumber)
            .ToListAsync();
    }

    public async Task<int> SessionCountForAsync(Guid cardId)
    {
        await using var scope = _provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.AgentSessions.AsNoTracking().CountAsync(s => s.CardId == cardId);
    }

    public int CardChangedFor(Guid cardId) => EventBus.PublishedEvents
        .Count(e => e.EventName == "CardChanged" && e.Payload.ToString()!.Contains(cardId.ToString()));

    public async ValueTask DisposeAsync()
    {
        await _provider.DisposeAsync();
        await _schema.DisposeAsync();
        try { Directory.Delete(_tempRoot, recursive: true); }
        catch (IOException) { }
    }

    /// <summary>No test here spawns a session; asking for an adapter is a bug in the test.</summary>
    private sealed class NoAdapterFactory : IAgentProtocolAdapterFactory
    {
        public IAgentProtocolAdapter Create(AgentKind kind) =>
            throw new InvalidOperationException("The sweep must never launch an agent session.");
    }

    /// <summary>An automated move cannot spawn, so it can never reach a worktree either.</summary>
    private sealed class NoWorktreeManager : IWorktreeManager
    {
        public Task<WorktreeInfo> CreateAsync(string repoPath, string cardId, string baseRef, CancellationToken ct) =>
            throw new InvalidOperationException("The sweep must never create a worktree.");

        public Task<IReadOnlyList<WorktreeInfo>> ListAsync(string repoPath, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<WorktreeInfo>>([]);

        public Task RemoveAsync(string repoPath, string worktreePath, CancellationToken ct) => Task.CompletedTask;

        public Task TouchAsync(string worktreePath, CancellationToken ct) => Task.CompletedTask;

        public Task<int> PruneStaleAsync(CancellationToken ct) => Task.FromResult(0);
    }

    private sealed class TransitionOptionsMonitor<T> : IOptionsMonitor<T>
    {
        public TransitionOptionsMonitor(T currentValue) => CurrentValue = currentValue;

        public T CurrentValue { get; }

        public T Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
