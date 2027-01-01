using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2928 review F2: creating an agent in a project with no board creates the project's first board, and that write reaches
/// the project list's remembered card-file warnings through the real composition (AgentService, the real EventBus's
/// BoardChanged, the shared CardFileBoardLookup), not through a call to the invalidator.
/// </summary>
[NotInParallel]
[ClassDataSource<AntiphonWebAppFactory>(Shared = SharedType.PerTestSession)]
[Category("Integration")]
public class ProjectWarningAgentBoardTests(AntiphonWebAppFactory factory)
{
    private Guid _projectId;
    private string? _directory;

    [Before(Test)]
    public Task ResetAsync() => factory.ResetAsync();

    [After(Test)]
    public async Task CleanupAsync()
    {
        if (_projectId != Guid.Empty)
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var boardIds = await db.Boards.Where(b => b.ProjectId == _projectId).Select(b => b.Id).ToListAsync();
            await db.Agents.Where(a => a.BoardId != null && boardIds.Contains(a.BoardId.Value)).ExecuteDeleteAsync();
            await db.BoardWorkflowDefinitions.Where(d => boardIds.Contains(d.BoardId)).ExecuteDeleteAsync();
            await db.BoardColumns.Where(c => boardIds.Contains(c.BoardId)).ExecuteDeleteAsync();
            await db.Boards.Where(b => boardIds.Contains(b.Id)).ExecuteDeleteAsync();
            await db.Projects.Where(p => p.Id == _projectId).ExecuteDeleteAsync();
            _projectId = Guid.Empty;
        }
        if (_directory is not null && Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    [Test]
    public async Task An_agent_that_creates_a_projects_first_board_drops_the_remembered_warnings()
    {
        _directory = Directory.CreateTempSubdirectory("antiphon-c2928-agent-").FullName;
        var now = DateTime.UtcNow;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var project = new Project
            {
                Id = Guid.NewGuid(),
                Name = $"C2928 agent project {Guid.NewGuid():N}",
                GitRepositoryUrl = "https://example.test/repo.git",
                LocalRepositoryPath = _directory,
                BaseBranch = "main",
                CreatedAt = now,
                UpdatedAt = now
            };
            db.Projects.Add(project);
            await db.SaveChangesAsync();
            _projectId = project.Id;
        }

        var cache = factory.Services.GetRequiredService<ProjectCardFileWarningCache>();
        var before = await InputsAsync();
        (await cache.GetAsync(_projectId, before, _ => Task.FromResult(new[] { "remembered" }), default)).ShouldBe(["remembered"]);
        (await cache.GetAsync(_projectId, await InputsAsync(), _ => Task.FromResult(new[] { "not-asked" }), default)).ShouldBe(["remembered"]);

        AgentDetailDto agent;
        using (var scope = factory.Services.CreateScope())
            agent = await scope.ServiceProvider.GetRequiredService<AgentService>().CreateAsync(
                new CreateAgentRequest($"C2928 agent {Guid.NewGuid():N}"[..24], _directory), default);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.Boards.SingleAsync(b => b.Id == agent.BoardId)).ProjectId.ShouldBe(_projectId);
        }
        // The list asks with the project's current inputs, which now name the agent's board.
        var after = await InputsAsync();
        after.BoardIds.ShouldContain(agent.BoardId!.Value);
        (await cache.GetAsync(_projectId, after, _ => Task.FromResult(new[] { "worked-out-again" }), default)).ShouldBe(["worked-out-again"]);
    }

    private async Task<ProjectCardFileInputs> InputsAsync()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var project = await db.Projects.AsNoTracking().SingleAsync(p => p.Id == _projectId);
        return await scope.ServiceProvider.GetRequiredService<CardTaskFileService>().ProjectWarningInputsAsync(project, default);
    }
}
