using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Antiphon.Tests.TestHelpers;

/// <summary>A reply service, a dispatched task with its session, and a finished turn of it, in the database the caller names.</summary>
internal static class AgentTaskReplySeeds
{
    public static AgentTaskReplyService CreateService(
        IServiceScopeFactory factory,
        DelegationSettings? settings = null,
        TimeProvider? timeProvider = null,
        ILogger<AgentTaskReplyService>? logger = null)
    {
        settings ??= new DelegationSettings { ReplyInlineMaxChars = 20_000 };
        return new AgentTaskReplyService(
            factory,
            Options.Create(settings),
            new MockEventBus(),
            timeProvider ?? TimeProvider.System,
            logger ?? NullLogger<AgentTaskReplyService>.Instance);
    }

    public static async Task<(AgentTask Task, Guid SessionId)> SeedDispatchedTaskAsync(
        string connectionString, string workingDirectory, Guid? parentSessionId = null, Action<AgentTask>? configure = null)
    {
        var sessionId = await SeedSessionAsync(connectionString, workingDirectory);
        var id = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = id,
            RootTaskId = id,
            ParentSessionId = parentSessionId,
            ReplyTo = parentSessionId is null ? AgentTaskReplyTo.None : AgentTaskReplyTo.Session,
            Title = "Seeded delegate",
            Goal = "Do the thing.",
            Kind = AgentTaskKind.Worker,
            Role = AgentTaskRole.Docs,
            ModelLevel = AgentModelLevel.Medium,
            Workspace = WorkspaceMode.Shared,
            WorkingDirectory = workingDirectory,
            AgentSessionId = sessionId,
            Status = AgentTaskStatus.Dispatched,
            CreatedAt = DateTime.UtcNow,
            DispatchedAt = DateTime.UtcNow,
        };
        configure?.Invoke(task);

        await using var db = CreateContext(connectionString);
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        return (task, sessionId);
    }

    public static async Task<Guid> SeedSessionAsync(string connectionString, string cwd)
    {
        var sessionId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await using var db = CreateContext(connectionString);
        db.AgentSessions.Add(new AgentSession
        {
            Id = sessionId,
            CardId = null,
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

    public static async Task SeedTurnAsync(
        string connectionString, Guid sessionId, string prompt, string? assistantText, int? inputTokens = null, int? outputTokens = null,
        int? cacheReadTokens = null, int? cacheCreationTokens = null, int entriesPerApiCall = 1,
        DateTime? timestamp = null, string? turnEndApiCallId = null, string? stopReason = null,
        bool closingVerdict = true)
    {
        assistantText = TurnSeeding.ApplyClosingVerdict(prompt, assistantText, closingVerdict);
        await using var db = CreateContext(connectionString);
        var seq = await db.TranscriptEntries
            .Where(t => t.AgentSessionId == sessionId)
            .MaxAsync(t => (long?)t.Sequence) ?? 0;

        db.TranscriptEntries.Add(NewEntry(sessionId, ++seq, TranscriptKinds.UserPrompt, prompt));
        if (assistantText is not null)
        {
            var apiCallId = $"msg_{Guid.NewGuid():N}";
            for (var i = 0; i < entriesPerApiCall; i++)
            {
                var entry = NewEntry(sessionId, ++seq, TranscriptKinds.AssistantText, assistantText);
                entry.ApiCallId = apiCallId;
                entry.Timestamp = timestamp;
                entry.InputTokens = inputTokens;
                entry.OutputTokens = outputTokens;
                entry.CacheReadTokens = cacheReadTokens;
                entry.CacheCreationTokens = cacheCreationTokens;
                db.TranscriptEntries.Add(entry);
            }
        }
        var end = NewEntry(sessionId, ++seq, TranscriptKinds.TurnEnd, null);
        end.StopReason = stopReason ?? TranscriptKinds.StopReasons.EndTurn;
        end.ApiCallId = turnEndApiCallId;
        db.TranscriptEntries.Add(end);
        await db.SaveChangesAsync();
    }

    private static TranscriptEntry NewEntry(Guid sessionId, long sequence, string kind, string? text) => new()
    {
        Id = Guid.NewGuid(),
        AgentSessionId = sessionId,
        Sequence = sequence,
        Kind = kind,
        Text = text,
        CreatedAt = DateTime.UtcNow,
    };

    private static AppDbContext CreateContext(string connectionString) => new(TestDbFixture.CreateDbContextOptions(connectionString));
}
