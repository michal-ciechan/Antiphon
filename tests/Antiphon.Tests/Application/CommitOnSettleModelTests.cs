using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

[Category("Integration")]
public sealed class CommitOnSettleModelTests
{
    [Test]
    public async Task Unset_task_policy_resolves_to_inherit()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        var id = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = id,
            RootTaskId = id,
            Title = "legacy",
            Goal = "legacy",
            Kind = AgentTaskKind.Worker,
            Role = AgentTaskRole.Custom,
            ModelLevel = AgentModelLevel.High,
            Workspace = WorkspaceMode.Shared,
            WorkingDirectory = isolated.ConnectionString,
            Status = AgentTaskStatus.Queued,
            CreatedAt = DateTime.UtcNow,
        };
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();

        await db.Entry(task).ReloadAsync();
        task.CommitOnSettle.ShouldBeNull();
        CommitOnSettlePolicyResolver.Resolve(task.CommitOnSettle, project: null, global: new DelegationSettings().CommitOnSettle)
            .ShouldBe(CommitOnSettleEffective.Tier1);
    }
}
