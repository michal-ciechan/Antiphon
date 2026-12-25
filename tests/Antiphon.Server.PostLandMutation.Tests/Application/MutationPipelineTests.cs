using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[ClassDataSource<AntiphonWebAppFactory>(Shared = SharedType.PerTestSession)]
public class MutationPipelineTests(AntiphonWebAppFactory factory)
{
    [Test]
    [NotInParallel]
    public async Task C470_code_settlement_persists_mutation_ready()
    {
        await factory.ResetAsync();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        using var workspace = new TempWorkspace();
        var card = await SeedCardAsync(db, CardStatus.InProgress, "CARD-0470");
        var parent = Guid.NewGuid();
        var session = Guid.NewGuid();
        await SeedSessionAsync(db, parent, workspace.Path);
        await SeedSessionAsync(db, session, workspace.Path);
        var task = await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Code, AgentTaskStatus.Dispatched,
            "Code settlement", cardId: card.Id, sessionId: session, dispatchedAt: DateTime.UtcNow.AddMinutes(-1));
        task.ParentSessionId = parent;
        task.ReplyTo = AgentTaskReplyTo.Session;
        const string artifact = "docs/superpowers/plans/2026-09-09-card-0470-code-mutation-split-plan.md";
        var artifactFile = Path.Combine(workspace.Path, artifact);
        Directory.CreateDirectory(Path.GetDirectoryName(artifactFile)!);
        await File.WriteAllTextAsync(artifactFile, "# CARD-0470 verification fixture\n");
        var report = "Ordinary V/R complete.\n--- next stage ---\nnext: mutation\nhandoff: original Code owner and SHA\nartifact: "
            + artifact + "\n" + DelegationReportFormatter.ReportToken(task.Id, "done");
        var entries = new[] { ("UserPrompt", DelegationReportFormatter.TaskMarker(task.Id)), ("AssistantText", report), ("TurnEnd", (string?)null) };
        for (var i = 0; i < entries.Length; i++)
            db.TranscriptEntries.Add(new TranscriptEntry { Id = Guid.NewGuid(), AgentSessionId = session,
                Sequence = i + 1, Kind = entries[i].Item1, Text = entries[i].Item2, CreatedAt = DateTime.UtcNow,
                StopReason = i == 2 ? "end_turn" : null });
        await db.SaveChangesAsync();
        await factory.Services.GetRequiredService<AgentTaskReplyService>().OnTurnEndAsync(session, default);
        using var readScope = factory.Services.CreateScope();
        var verify = readScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        settled.Status.ShouldBe(AgentTaskStatus.Succeeded);
        settled.NextStage.ShouldBe(PipelineHandoffKind.Mutation);
        settled.NextHandoff.ShouldBe("original Code owner and SHA");
        settled.DeliverablePath.ShouldBe(artifact);
        var note = await verify.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == parent && m.Origin == QueuedMessageOrigin.Delegation);
        note.Body.ShouldContain("next=mutation");
        var pipeline = await CreateService(verify).GetAsync(default);
        pipeline.Stages.Single(s => s.Role == AgentTaskRole.Mutation).Ready.Where(r => r.Card.Id == card.Id)
            .ShouldHaveSingleItem().SourcePlanTaskId.ShouldBe(task.Id);
    }

    [Test]
    [NotInParallel]
    public async Task C470_storage_and_http_enum_contract()
    {
        await factory.ResetAsync();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        using var workspace = new TempWorkspace();
        foreach (var role in new[] { AgentTaskRole.Code, AgentTaskRole.Review, AgentTaskRole.Mutation })
        {
            var task = await SeedTaskAsync(db, workspace.Path, role, AgentTaskStatus.Succeeded,
                "storage " + role, nextStage: role == AgentTaskRole.Mutation ? PipelineHandoffKind.Mutation : PipelineHandoffKind.Review);
            using var readScope = factory.Services.CreateScope();
            var read = readScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var persisted = await read.AgentTasks.SingleAsync(t => t.Id == task.Id);
            persisted.Role.ShouldBe(role);
            persisted.NextStage.ShouldBe(task.NextStage);
            var response = await client.GetAsync("/api/agent-tasks/" + task.Id);
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            json.RootElement.GetProperty("summary").GetProperty("role").GetString().ShouldBe(role.ToString());
            json.RootElement.GetProperty("nextStage").GetString().ShouldBe(task.NextStage.ToString());
        }
        using var pipeline = JsonDocument.Parse(await client.GetStringAsync("/api/agent-tasks/pipeline"));
        var stage = pipeline.RootElement.GetProperty("stages").EnumerateArray().Single(s => s.GetProperty("role").GetString() == "Mutation");
        stage.GetProperty("recommendedInFlight").GetInt32().ShouldBe(1);
    }

    [Test]
    [NotInParallel]
    [Arguments(AgentTaskStatus.Queued)]
    [Arguments(AgentTaskStatus.Working)]
    public async Task C470_open_mutation_consumes_ready(AgentTaskStatus openStatus)
    {
        await factory.ResetAsync();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        using var workspace = new TempWorkspace();
        var card = await SeedCardAsync(db, CardStatus.Review, "CARD-0470");
        var code = await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Code, AgentTaskStatus.Succeeded,
            "code", cardId: card.Id, createdAt: DateTime.UtcNow.AddMinutes(-30), completedAt: DateTime.UtcNow.AddMinutes(-20),
            nextStage: PipelineHandoffKind.Mutation);
        var before = await CreateService(db).GetAsync(default);
        before.Stages.Single(s => s.Role == AgentTaskRole.Mutation).Ready.Where(r => r.Card.Id == card.Id)
            .ShouldHaveSingleItem().SourcePlanTaskId.ShouldBe(code.Id);

        await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Mutation, openStatus,
            "mutation", cardId: card.Id, createdAt: DateTime.UtcNow.AddMinutes(-10));

        var after = await CreateService(db).GetAsync(default);
        after.Stages.Single(s => s.Role == AgentTaskRole.Mutation).Ready.Where(r => r.Card.Id == card.Id)
            .ShouldBeEmpty();
    }

    [Test]
    [NotInParallel]
    [Arguments(AgentTaskStatus.Queued, PipelineHandoffKind.Review)]
    [Arguments(AgentTaskStatus.Working, PipelineHandoffKind.Review)]
    [Arguments(AgentTaskStatus.Queued, PipelineHandoffKind.Land)]
    [Arguments(AgentTaskStatus.Working, PipelineHandoffKind.Land)]
    public async Task C470_mutation_completion_consumes_ready(AgentTaskStatus openStatus, PipelineHandoffKind destination)
    {
        await factory.ResetAsync();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        using var workspace = new TempWorkspace();
        var card = await SeedCardAsync(db, CardStatus.Review, "CARD-0470");
        var code = await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Code, AgentTaskStatus.Succeeded,
            "code", cardId: card.Id, createdAt: DateTime.UtcNow.AddMinutes(-30), completedAt: DateTime.UtcNow.AddMinutes(-20),
            deliverablePath: "docs/superpowers/plans/2026-09-09-card-0470-code-mutation-split-plan.md", nextStage: PipelineHandoffKind.Mutation, nextHandoff: "owner and SHA");
        var first = await CreateService(db).GetAsync(default);
        first.Stages.Single(s => s.Role == AgentTaskRole.Mutation).Ready.Where(r => r.Card.Id == card.Id)
            .ShouldHaveSingleItem().SourcePlanTaskId.ShouldBe(code.Id);
        var mutation = await SeedTaskAsync(db, workspace.Path, AgentTaskRole.Mutation, openStatus,
            "mutation", cardId: card.Id, createdAt: DateTime.UtcNow.AddMinutes(-10));
        var parent = Guid.NewGuid();
        var session = Guid.NewGuid();
        await SeedSessionAsync(db, parent, workspace.Path);
        await SeedSessionAsync(db, session, workspace.Path);
        mutation.Status = AgentTaskStatus.Working;
        mutation.DispatchedAt = DateTime.UtcNow.AddMinutes(-9);
        mutation.AgentSessionId = session;
        mutation.ParentSessionId = parent;
        mutation.ReplyTo = AgentTaskReplyTo.Session;
        var artifactFile = Path.Combine(workspace.Path, code.DeliverablePath!);
        Directory.CreateDirectory(Path.GetDirectoryName(artifactFile)!);
        await File.WriteAllTextAsync(artifactFile, "# Mutation verification fixture\n");
        var token = destination == PipelineHandoffKind.Review ? "review" : "land";
        var report = "Mutation complete.\n--- next stage ---\nnext: " + token
            + "\nhandoff: original Code owner\nartifact: " + code.DeliverablePath
            + "\n" + DelegationReportFormatter.ReportToken(mutation.Id, "done");
        var entries = new[] { ("UserPrompt", DelegationReportFormatter.TaskMarker(mutation.Id)),
            ("AssistantText", report), ("TurnEnd", (string?)null) };
        for (var i = 0; i < entries.Length; i++)
            db.TranscriptEntries.Add(new TranscriptEntry { Id = Guid.NewGuid(), AgentSessionId = session,
                Sequence = i + 1, Kind = entries[i].Item1, Text = entries[i].Item2, CreatedAt = DateTime.UtcNow,
                StopReason = i == 2 ? "end_turn" : null });
        await db.SaveChangesAsync();
        await factory.Services.GetRequiredService<AgentTaskReplyService>().OnTurnEndAsync(session, default);
        using var readScope = factory.Services.CreateScope();
        var verify = readScope.ServiceProvider.GetRequiredService<AppDbContext>();
        // Verify settlement independently of the stage predicate: PC-2b must reach the
        // final pipeline projection, whose production query applies AgentTaskRoles.Stage.
        var settled = await verify.AgentTasks.SingleAsync(t => t.Id == mutation.Id);
        settled.Status.ShouldBe(AgentTaskStatus.Succeeded);
        settled.NextStage.ShouldBe(destination);
        settled.NextHandoff.ShouldBe("original Code owner");
        settled.DeliverablePath.ShouldBe(code.DeliverablePath);
        var note = await verify.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == parent && m.Origin == QueuedMessageOrigin.Delegation);
        note.Body.ShouldContain("next=" + token);
        var after = await CreateService(verify).GetAsync(default);
        var review = after.Stages.Single(s => s.Role == AgentTaskRole.Review).Ready.Where(r => r.Card.Id == card.Id);
        if (destination == PipelineHandoffKind.Review)
            review.ShouldHaveSingleItem().SourcePlanTaskId.ShouldBe(mutation.Id);
        else
            review.ShouldBeEmpty();
        after.Stages.Single(s => s.Role == AgentTaskRole.Mutation).Ready.Where(r => r.Card.Id == card.Id).ShouldBeEmpty();
    }

    private static AgentTaskPipelineStatusService CreateService(
        AppDbContext db, DelegationSettings? settings = null)
    {
        var resolved = settings ?? new DelegationSettings();
        var options = Options.Create(resolved);
        return new AgentTaskPipelineStatusService(
            new AgentTaskPipelineStatusStore(db),
            options,
            new AreaMapLoader(options, NullLogger<AreaMapLoader>.Instance),
            TimeProvider.System);
    }

    private static AppDbContext CreateContext(IsolatedTestSchema schema) =>
        new(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));

    private static DateTime? Truncate(DateTime? value) =>
        value is DateTime utc
            ? DateTime.SpecifyKind(new DateTime(utc.Ticks / 10 * 10, DateTimeKind.Utc), DateTimeKind.Utc)
            : null;

    private static async Task<AgentTask> SeedTaskAsync(
        AppDbContext db,
        string directory,
        AgentTaskRole role,
        AgentTaskStatus status,
        string title,
        DateTime? createdAt = null,
        DateTime? dispatchedAt = null,
        DateTime? completedAt = null,
        Guid? cardId = null,
        Guid? sessionId = null,
        WorkspaceMode workspace = WorkspaceMode.Shared,
        string? repoPath = null,
        string? deliverablePath = null,
        string? scope = null,
        AgentKind agentKind = AgentKind.ClaudeCode,
        AgentModelLevel modelLevel = AgentModelLevel.High,
        string? worktreeBranch = null,
        DateTime? landRequestedAt = null,
        PipelineHandoffKind? nextStage = null,
        string? nextHandoff = null)
    {
        var id = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var task = new AgentTask
        {
            Id = id,
            RootTaskId = id,
            Title = title,
            Goal = title,
            Role = role,
            Status = status,
            Workspace = workspace,
            WorkingDirectory = directory,
            RepoPath = repoPath,
            Scope = scope,
            CardId = cardId,
            AgentSessionId = sessionId,
            AgentKind = agentKind,
            ModelLevel = modelLevel,
            WorktreeBranch = worktreeBranch,
            LandRequestedAt = Truncate(landRequestedAt),
            AgentName = status is AgentTaskStatus.Dispatched or AgentTaskStatus.Working ? "delegate" : null,
            DispatchedAt = Truncate(dispatchedAt),
            CompletedAt = Truncate(completedAt),
            DeliverablePath = deliverablePath,
            NextStage = nextStage,
            NextHandoff = nextHandoff,
            CreatedAt = Truncate(createdAt ?? now)!.Value,
        };
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        return task;
    }

    private static async Task SeedSessionAsync(AppDbContext db, Guid sessionId, string cwd)
    {
        var now = DateTime.UtcNow;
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
    }

    private static async Task<Card> SeedCardAsync(
        AppDbContext db, CardStatus status, string identifier, bool archived = false)
    {
        var now = DateTime.UtcNow;
        var project = new Project
        {
            Id = Guid.NewGuid(),
            Name = $"pipe-{Guid.NewGuid():N}",
            GitRepositoryUrl = "https://example.test/pipe.git",
            CreatedAt = now,
            UpdatedAt = now,
        };
        var board = new Board
        {
            Id = Guid.NewGuid(),
            ProjectId = project.Id,
            Name = $"Pipe {identifier}",
            MaxConcurrentSessions = 1,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var column = new BoardColumn
        {
            Id = Guid.NewGuid(),
            BoardId = board.Id,
            StateKey = status.ToString().ToLowerInvariant(),
            Name = status.ToString(),
            ColumnOrder = 0,
            CardStatus = status,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var card = new Card
        {
            Id = Guid.NewGuid(),
            BoardId = board.Id,
            BoardColumnId = column.Id,
            Identifier = identifier,
            Title = $"{identifier} title",
            Description = "Pipeline test.",
            Status = status,
            ArchivedAt = archived ? now : null,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.AddRange(project, board, column, card);
        await db.SaveChangesAsync();
        return card;
    }

    private sealed class TempWorkspace : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("antiphon-pipe").FullName;

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch (IOException) { }
        }
    }
}
