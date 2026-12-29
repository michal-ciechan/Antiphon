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

namespace Antiphon.Tests.Application;

/// <summary>Settlement over a real database and queue with a stopper that saves like the real one, and the task, session and turn it settles.</summary>
internal static class SettlementRaceKit
{
    internal static ServiceProvider BuildHarness(Action<IServiceCollection>? configure = null, string? connectionString = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseNpgsql(connectionString ?? TestDbFixture.ConnectionString));
        services.AddSingleton<IEventBus, MockEventBus>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Options.Create(new SupervisionSettings()));
        services.AddSingleton(Options.Create(new ChannelBridgeSettings()));
        services.AddSingleton(Options.Create(new AgentSessionSettings()));
        services.AddSingleton(Options.Create(new DelegationSettings
        {
            PoolReservedForCallerMinutes = 2,
            PoolIdleRetireMinutes = 5,
            PoolMaxIdlePerDirectory = 3,
            MaxConcurrentTasks = 512,
            ReplyInlineMaxChars = 20_000,
        }));
        services.AddOptions<AgentRegistrySettings>().Configure(s =>
        {
            s.DefaultDefinition = "claude";
            s.Definitions["claude"] = new AgentDefinition { Kind = "ClaudeCode", Exe = "claude" };
        });
        services.AddSingleton<AgentRegistry>();
        services.AddSingleton<AgentSessionLaunchQueue>();
        services.TryAddScoped<IAgentSessionLaunchQueueStore, AgentSessionLaunchQueueStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddSingleton<AgentSessionRuntime>();
        services.TryAddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
        services.TryAddScoped<ISessionMessageQueueStore, SessionMessageQueueStore>();
        services.AddSingleton<SessionMessageQueueService>();
        services.AddSingleton<DelegationWorkspaceResolver>();
        services.AddDelegationWorktreeGraph(new GitSettings
        {
            WorktreeBasePath = Path.Combine(Path.GetTempPath(), "antiphon-settle-race-wt"),
        });
        services.TryAddScoped<IAgentTaskStore, AgentTaskStore>();
        services.AddScoped<AgentTaskService>();
        services.TryAddScoped<IAgentTaskReplyStore, AgentTaskReplyStore>();
        services.AddSingleton<AgentTaskReplyService>();
        services.AddPhase9DispatcherStore();
        services.AddScoped<AgentTaskDispatcher>();
        services.AddSingleton<DeferredReportSweepMarks>();
        // Production-shaped: real SaveChanges on the scoped AppDbContext, then the concurrent
        // RetireIdleWarmAgentsAsync tick (own scope, like the 5s hosted sweep).
        services.AddScoped<IDelegateSessionStopper, FlushingSessionStopper>();
        configure?.Invoke(services);
        return services.BuildServiceProvider();
    }

    /// <summary>
    /// Two SaveChanges like AgentSessionService.KillAsync (session → Stopping, then Stopped),
    /// then a concurrent pool-sweeper tick on a fresh context. Not a RecordingSessionStopper
    /// no-op: today's code reproduces the miss against this stopper.
    /// </summary>
    private sealed class FlushingSessionStopper : IDelegateSessionStopper
    {
        private static readonly AsyncLocal<bool> Retiring = new();

        private readonly AppDbContext _db;
        private readonly IServiceScopeFactory _scopes;

        public FlushingSessionStopper(AppDbContext db, IServiceScopeFactory scopes)
        {
            _db = db;
            _scopes = scopes;
        }

        public async Task KillAsync(Guid sessionId, CancellationToken ct)
        {
            var session = await _db.AgentSessions.FirstAsync(s => s.Id == sessionId, ct);
            session.Status = SessionStatus.Stopping;
            session.LastSeenAt = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);

            session.Status = SessionStatus.Stopped;
            session.EndedAt = DateTime.UtcNow;
            session.LastSeenAt = session.EndedAt.Value;
            await _db.SaveChangesAsync(ct);

            if (Retiring.Value)
                return;

            Retiring.Value = true;
            try
            {
                await using var tick = _scopes.CreateAsyncScope();
                var dispatcher = tick.ServiceProvider.GetRequiredService<AgentTaskDispatcher>();
                await dispatcher.RetireIdleWarmAgentsAsync(ct);
            }
            finally
            {
                Retiring.Value = false;
            }
        }
    }

    internal static async Task<(AgentTask Task, Guid SessionId)> SeedSharedTaskAsync(
        string workingDirectory, Guid parentSessionId, string? connectionString = null)
    {
        var sessionId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var agentName = $"task-{taskId:N}"[..13];
        var task = new AgentTask
        {
            Id = taskId,
            RootTaskId = taskId,
            ParentSessionId = parentSessionId,
            ReplyTo = AgentTaskReplyTo.Session,
            Title = "CARD-0320 concurrent settle",
            Goal = "Settle once.",
            Kind = AgentTaskKind.Worker,
            Role = AgentTaskRole.Docs,
            ModelLevel = AgentModelLevel.Medium,
            Workspace = WorkspaceMode.Shared,
            WorkingDirectory = workingDirectory,
            AgentId = agentId,
            AgentName = agentName,
            AgentSessionId = sessionId,
            Ephemeral = true,
            Status = AgentTaskStatus.Dispatched,
            CreatedAt = now,
            DispatchedAt = now,
        };

        await using var db = CreateContext(connectionString);
        db.AgentSessions.Add(new AgentSession
        {
            Id = sessionId,
            DefinitionName = "fake",
            AgentKind = AgentKind.ClaudeCode,
            Status = SessionStatus.Running,
            Cwd = workingDirectory,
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
            WorkingDirectory = workingDirectory,
            Details = "CARD-0320 shared delegate.",
            Status = AgentStatus.Running,
            ModelLevel = AgentModelLevel.Medium,
            IsPoolDelegate = true,
            PersistentSessionId = sessionId.ToString("D"),
            CreatedAt = now,
            UpdatedAt = now,
        });
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        return (task, sessionId);
    }

    internal static async Task<Guid> SeedSessionAsync(string cwd, string? connectionString = null)
    {
        var sessionId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await using var db = CreateContext(connectionString);
        db.AgentSessions.Add(new AgentSession
        {
            Id = sessionId,
            DefinitionName = "fake",
            AgentKind = AgentKind.ClaudeCode,
            Status = SessionStatus.Running,
            Cwd = cwd,
            Cols = 120,
            Rows = 30,
            CreatedAt = now,
            StartedAt = now,
            LastSeenAt = now,
        });
        await db.SaveChangesAsync();
        return sessionId;
    }

    internal static async Task SeedMarkedTurnAsync(
        Guid sessionId, Guid taskId, string report, string verdict = "done", string? connectionString = null)
    {
        var prompt = DelegationReportFormatter.TaskMarker(taskId) + "\n\nDo the thing.";
        var body = report.TrimEnd() + "\n" + DelegationReportFormatter.ReportToken(taskId, verdict);
        await using var db = CreateContext(connectionString);
        var seq = await db.TranscriptEntries
            .Where(t => t.AgentSessionId == sessionId)
            .MaxAsync(t => (long?)t.Sequence) ?? 0;

        db.TranscriptEntries.Add(NewEntry(sessionId, ++seq, TranscriptKinds.UserPrompt, prompt));
        db.TranscriptEntries.Add(NewEntry(sessionId, ++seq, TranscriptKinds.AssistantText, body));
        var end = NewEntry(sessionId, ++seq, TranscriptKinds.TurnEnd, null);
        end.StopReason = TranscriptKinds.StopReasons.EndTurn;
        db.TranscriptEntries.Add(end);
        await db.SaveChangesAsync();
    }

    internal static TranscriptEntry NewEntry(Guid sessionId, long sequence, string kind, string? text) => new()
    {
        Id = Guid.NewGuid(),
        AgentSessionId = sessionId,
        Sequence = sequence,
        Kind = kind,
        Text = text,
        CreatedAt = DateTime.UtcNow,
    };

    internal static AppDbContext CreateContext(string? connectionString = null) => new(TestDbFixture.CreateDbContextOptions(connectionString));
}
