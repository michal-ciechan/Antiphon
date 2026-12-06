using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9OrchestratorWorkspaceWarningStoreTests
{
    private static readonly DateTime At = new(2026, 12, 6, 11, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Attachment_board_project_and_incident_reads_are_untracked_and_filter_as_the_service_did()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (boardId, _) = await Phase9Rows.BoardWithCardAsync(db, "CARD-0251");
        var projectId = await db.Boards.Where(b => b.Id == boardId).Select(b => b.ProjectId).SingleAsync();
        var project = await db.Projects.SingleAsync(p => p.Id == projectId);
        project.LocalRepositoryPath = @"C:\repos\Warnings";
        var sibling = new Project
        {
            Id = Guid.NewGuid(), Name = "phase9 sibling " + Guid.NewGuid().ToString("N"),
            GitRepositoryUrl = "https://example.test/s.git", LocalRepositoryPath = "C:/repos/Warnings-sibling",
            CreatedAt = At, UpdatedAt = At,
        };
        var agent = new Agent
        {
            Id = Guid.NewGuid(), Name = "oww-phase9", Slug = "oww-phase9", WorkingDirectory = Path.GetTempPath(),
            Details = "phase9", Status = AgentStatus.Running, ModelLevel = AgentModelLevel.High, CreatedAt = At, UpdatedAt = At,
        };
        db.AddRange(sibling, agent);
        db.AgentBundleAttachments.AddRange(
            new AgentBundleAttachment { AgentId = agent.Id, BundleKey = "zeta", Position = 1, CreatedAt = At },
            new AgentBundleAttachment { AgentId = agent.Id, BundleKey = "orchestrator", Position = 0, CreatedAt = At },
            new AgentBundleAttachment { AgentId = agent.Id, BundleKey = "alpha", Position = 1, CreatedAt = At });
        db.AgentIncidents.AddRange(
            Incident(agent.Id, AgentIncidentKind.OrchestratorWorkspaceUnconfigured, "fp=aaaa"),
            Incident(agent.Id, AgentIncidentKind.PolicyRefreshed, "fp=bbbb"));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new OrchestratorWorkspaceWarningStore(db);

        (await store.ReadBundleAttachmentsAsync(agent.Id, default)).Select(r => r.BundleKey)
            .ShouldBe(["orchestrator", "alpha", "zeta"]);
        (await store.ReadBundleAttachmentsAsync(Guid.NewGuid(), default)).ShouldBeEmpty();
        (await store.ReadBoardProjectAsync(boardId, default)).ShouldBe((true, projectId));
        (await store.ReadBoardProjectAsync(Guid.NewGuid(), default)).ShouldBe((false, Guid.Empty));
        (await store.FindProjectAsync(projectId, default))!.LocalRepositoryPath.ShouldBe(@"C:\repos\Warnings");
        (await store.FindProjectAsync(Guid.NewGuid(), default)).ShouldBeNull();

        // WorkingDirectoryIdentity.CandidatePattern(@"c:\repos\warnings\"): slashes, no trailing one, ASCII lower case.
        var candidates = await store.ListRepositoryPathCandidatesAsync("c:/repos/warnings", default);
        candidates.Select(p => p.Id).ShouldBe([projectId], "the sibling does not share the full spelling");

        (await store.HasWarningAsync(agent.Id, "fp=aaaa", default)).ShouldBeTrue();
        (await store.HasWarningAsync(agent.Id, "fp=bbbb", default)).ShouldBeFalse("another kind");
        (await store.HasWarningAsync(Guid.NewGuid(), "fp=aaaa", default)).ShouldBeFalse();
        db.ChangeTracker.Entries().ShouldBeEmpty();

        store.AddIncident(Incident(agent.Id, AgentIncidentKind.OrchestratorWorkspaceUnconfigured, "fp=cccc"));
        await db.SaveChangesAsync();
        (await store.HasWarningAsync(agent.Id, "fp=cccc", default)).ShouldBeTrue();
    }

    private static AgentIncident Incident(Guid agentId, AgentIncidentKind kind, string key) => new()
    {
        Id = Guid.NewGuid(), AgentId = agentId, Kind = kind, Severity = AlertSeverity.Warning, Message = "m",
        FailureReason = key, CreatedAt = At,
    };
}
